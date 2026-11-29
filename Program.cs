using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;

internal static class Program
{
    private static readonly Regex RequestMarker = new(
        @"^\[AUTO-ZENSTUDY:(?<report>report:)?(?<id>[0-9]+):(?<token>[a-f0-9]{32})\](?: \[教材:(?<title>[^\[\]\r\n]{1,90})\])?(?: |$)",
        RegexOptions.CultureInvariant);
    private static readonly Regex MaterialPath = new(
        @"^/courses/[0-9]+/chapters/[0-9]+/(?<type>evaluation_test|essay_test|evaluation_report|essay_report|report)/(?<id>[0-9]+)/?$",
        RegexOptions.CultureInvariant);
    private static readonly Regex MuseComposerName = new(
        @"^(?:メッセージ(?:を入力(?:してください)?)?|返信(?:を入力(?:してください)?)?|Museに(?:メッセージを送信|質問)|Message(?: Muse)?|Reply(?: to Muse)?|Ask Muse)(?:\.{3}|…)?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SendButtonName = new(
        @"^(?:(?:メッセージ|プロンプト)を(?:送信(?:する)?|送る)|送信(?:する)?|Send(?: (?:message|prompt))?)(?:\s*[（(].*[)）])?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex MicrophoneName = new(
        @"マイク|音声|話す|microphone|voice|dictat",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private const string MuseExtension = "jnakhhjmpmoohbjgfccbccfoifnmbdjd";
    private static readonly HashSet<string> MuseHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "muse.ai", "production.museai.com", "agent.meta.ai", "hatch.meta.ai", "hatch.club", "hatch.ecto1.ai",
    };

    private static readonly HashSet<string> Submitted = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, SendAttempt> SendAttempts = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, DraftInput> DraftInputs = new(StringComparer.Ordinal);
    private static string previousStatus = "";
    private static string lastTargetToken = "";
    private static int checkInterval = 900;

    private enum Draft { Unknown, Empty, Ours, Legacy, Partial, Other }
    private enum SendMethod { Invoke, Click, Enter }
    private sealed record Prompt(string Current, string[] OlderTexts);
    private sealed record SendAttempt(SendMethod Method, long StartedAt);
    private sealed class DraftInput
    {
        public bool HasWritten { get; set; }
        public bool Interrupted { get; set; }
        public int FailedAttempts { get; set; }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args is ["--self-test"]) return SelfTest();

        using var mutex = new Mutex(true, @"Local\ZenStudyMuseBridge-v1", out var firstInstance);
        if (!firstInstance)
        {
            Console.WriteLine("auto zenstudy の補助アプリはすでに起動しています。");
            return 1;
        }

        Console.Title = "auto zenstudy 1.0.0";
        Console.WriteLine("ZEN Studyのタブを選び、Museのサイドパネルを開いたままにしてください。");
        Console.WriteLine("ユーザースクリプト側で「開始」を押すと確認テストとレポートの依頼を待ち受けます。");
        Console.WriteLine("終了するにはこのウィンドウを閉じます。");
        while (true)
        {
            try
            {
                CheckBrowser();
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException
                or COMException or ArgumentException)
            {
                Status("ブラウザーの画面を再確認しています。");
            }
            Thread.Sleep(checkInterval);
        }
    }

    private static void CheckBrowser()
    {
        checkInterval = 900;
        var candidates = Native.VisibleWindows().Where(window =>
        {
            var request = RequestMarker.Match(Native.Title(window));
            return request.Success && !Submitted.Contains(request.Groups["token"].Value) && IsBrowser(window);
        }).ToArray();
        var window = SelectWindow(Native.GetForegroundWindow(), candidates);
        if (window == IntPtr.Zero)
        {
            if (candidates.Length > 1) Status("依頼待ちのウィンドウが複数あります。対象のブラウザーを選んでください。");
            return;
        }
        var match = RequestMarker.Match(Native.Title(window));
        if (!match.Success) return;
        var id = match.Groups["id"].Value;
        var report = match.Groups["report"].Success;
        var token = match.Groups["token"].Value;
        checkInterval = 180;
        if (lastTargetToken != token)
        {
            lastTargetToken = token;
            Status($"{(report ? "レポート" : "確認テスト")} {id} の依頼を検出しました。");
        }

        var root = AutomationElement.FromHandle(window);
        var url = ReadAddress(root, id, report);
        if (url is null && Native.IsIconic(window) && Native.TryActivate(window))
            url = ReadAddress(root, id, report);
        if (url is null)
        {
            Status("対象教材のURLをアドレスバーから確認できません。");
            return;
        }

        var composer = FindComposer(root);
        if (composer is null)
        {
            Status("Museのサイドパネルを開き、メッセージ欄が使える状態にしてください。");
            return;
        }
        var prompt = BuildPrompts(url, report, match.Groups["title"].Value);
        if (SendAttempts.TryGetValue(token, out var attempt))
        {
            CheckSend(window, root, token, url, composer, prompt, ReadDraft(composer.Element, prompt), attempt);
            return;
        }
        if (Elements(composer.Panel, ControlType.Button).Any(element => IsUsable(element)
                && IsStopTask(Compact(element.Current.Name))))
        {
            Status("Museの実行中の作業が終わるのを待っています。");
            return;
        }
        if (!DraftInputs.TryGetValue(token, out var input))
            DraftInputs[token] = input = new DraftInput();
        if (Native.MouseButtonDown())
        {
            if (input.HasWritten) MarkInterrupted(input);
            return;
        }

        var draft = ReadDraft(composer.Element, prompt, interrupted: input.Interrupted);
        if (input.HasWritten && draft != Draft.Ours && !CanUseComposer(window, composer))
        {
            MarkInterrupted(input);
            if (!FocusComposer(window, root, token, url, composer.Element)) return;
            var updated = FindComposer(root);
            if (updated is null) return;
            composer = updated;
        }
        draft = ReadVerifiedDraft(window, composer, prompt, allowCopy: input.HasWritten, interrupted: input.Interrupted);
        if (CanPrepare(draft))
        {
            composer = PrepareComposer(window, root, token, url, composer, prompt, input);
            if (composer is null) return;
            draft = ReadVerifiedDraft(window, composer, prompt);
        }
        if (draft != Draft.Ours)
        {
            Status("Museの入力欄に別の下書きがあるか、依頼文を確認できません。");
            return;
        }
        StartSend(window, root, token, url, composer, prompt);
    }

    private static IntPtr SelectWindow(IntPtr foreground, IntPtr[] candidates) =>
        candidates.Contains(foreground) ? foreground : candidates.Length == 1 ? candidates[0] : IntPtr.Zero;

    private static bool IsBrowser(IntPtr window)
    {
        Native.GetWindowThreadProcessId(window, out var processId);
        if (processId == 0) return false;
        using var process = Process.GetProcessById((int)processId);
        return process.ProcessName is "brave" or "chrome";
    }

    private static Composer? PrepareComposer(IntPtr window, AutomationElement root, string token, Uri url,
        Composer composer, Prompt prompt, DraftInput input)
    {
        var control = FindControlTab(composer.Panel, composer.Element);
        if (control is not null && control.TryGetCurrentPattern(InvokePattern.Pattern, out var tabPattern))
        {
            if (Native.MouseButtonDown() || !StillOnTest(window, root, token, url)) return null;
            ((InvokePattern)tabPattern).Invoke();
            Thread.Sleep(350);
            if (!StillOnTest(window, root, token, url)) return null;
            var updated = FindComposer(root);
            if (updated is null) return null;
            composer = updated;
        }

        var draft = ReadVerifiedDraft(window, composer, prompt, allowCopy: input.HasWritten, interrupted: input.Interrupted);
        if (draft == Draft.Ours) return composer;
        if (!CanPrepare(draft)) return null;
        if (Native.MouseButtonDown() || !StillOnTest(window, root, token, url)) return null;
        if (Native.GetForegroundWindow() != window && TrySetValue(composer.Element, prompt.Current))
        {
            input.HasWritten = true;
            Thread.Sleep(350);
            var written = WaitForDraft(root, prompt, Draft.Ours);
            if (written is not null) return written;
            if (ReadDraft(composer.Element, prompt, interrupted: input.Interrupted) != draft) return null;
        }

        if (!FocusComposer(window, root, token, url, composer.Element)) return null;
        if (ReadVerifiedDraft(window, composer, prompt, allowCopy: input.HasWritten, interrupted: input.Interrupted) != draft
            || !CanUseComposer(window, composer)) return null;
        if (input.FailedAttempts >= 3)
        {
            Status("入力の確認に3回失敗しました。Museの入力欄を確認してください。");
            return null;
        }
        var wasInterrupted = input.Interrupted;
        var replace = draft != Draft.Empty;
        bool CanWrite() => CanUseComposer(window, composer);
        if (!Native.TryPaste(window, prompt.Current, replace, CanWrite)
            && !Native.TypeText(window, prompt.Current, replace, CanWrite))
        {
            if (!CanWrite()) MarkInterrupted(input);
            else
            {
                input.FailedAttempts++;
                Status("Museへの入力に失敗しました。入力欄を確認してください。");
            }
            return null;
        }
        input.HasWritten = true;
        var focusLost = false;
        var ready = WaitForDraft(root, prompt, Draft.Ours, observed =>
        {
            focusLost = !CanUseComposer(window, observed);
            return !focusLost;
        });
        if (focusLost)
        {
            MarkInterrupted(input);
            return null;
        }
        if (ready is null)
        {
            var updated = FindComposer(root);
            if (updated is null || !CanUseComposer(window, updated))
            {
                MarkInterrupted(input);
                return null;
            }
            if (ReadVerifiedDraft(window, updated, prompt) == Draft.Ours) ready = updated;
            else
            {
                input.FailedAttempts++;
                Status("Museに入力しましたが、依頼文の全文を確認できませんでした。");
            }
        }
        if (ready is not null && wasInterrupted) Status("Museの入力欄を確認し、依頼の送信を再開します。");
        return ready;
    }

    private static void MarkInterrupted(DraftInput input)
    {
        input.Interrupted = input.HasWritten;
        input.FailedAttempts = 0;
        Status("入力操作が中断されました。同じ教材の入力欄を確認して再開します。");
    }

    private static bool CanUseComposer(IntPtr window, Composer composer) =>
        !Native.MouseButtonDown() && Native.GetForegroundWindow() == window
        && IsWithin(AutomationElement.FocusedElement, composer.Element);

    private static bool TrySetValue(AutomationElement element, string prompt)
    {
        if (!element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
            || ((ValuePattern)pattern).Current.IsReadOnly) return false;
        try
        {
            ((ValuePattern)pattern).SetValue(prompt);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or COMException or ArgumentException)
        {
            return false;
        }
    }

    private static Composer? WaitForDraft(AutomationElement root, Prompt prompt, Draft expected,
        Func<Composer, bool>? canRead = null)
    {
        for (var i = 0; i < 4; i++)
        {
            Thread.Sleep(150);
            var composer = FindComposer(root);
            if (composer is null) continue;
            if (canRead is not null && !canRead(composer)) return null;
            if (ReadDraft(composer.Element, prompt) == expected) return composer;
        }
        return null;
    }

    private static void StartSend(IntPtr window, AutomationElement root, string token, Uri url,
        Composer composer, Prompt prompt)
    {
        var send = FindSendButton(composer.Panel, composer.Element);
        if (Native.MouseButtonDown() || !StillOnTest(window, root, token, url)
            || ReadVerifiedDraft(window, composer, prompt) != Draft.Ours
            || !StillOnTest(window, root, token, url) || Native.MouseButtonDown()) return;
        if (send is not null && send.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern))
        {
            SendAttempts[token] = new(SendMethod.Invoke, Environment.TickCount64);
            ((InvokePattern)pattern).Invoke();
            Status("Museの送信ボタンを操作しました。");
            return;
        }
        if (send is not null && ClickSend(window, root, token, url, prompt)) return;
        if (!FocusComposer(window, root, token, url, composer.Element)
            || ReadVerifiedDraft(window, composer, prompt) != Draft.Ours
            || !IsWithin(AutomationElement.FocusedElement, composer.Element)) return;
        SendAttempts[token] = new(SendMethod.Enter, Environment.TickCount64);
        if (Native.PressEnter(window, () => CanUseComposer(window, composer))) Status("Museに送信キーを送りました。");
        else
        {
            SendAttempts.Remove(token);
            Status("送信操作に失敗しました。Museの入力欄を確認してください。");
        }
    }

    private static void CheckSend(IntPtr window, AutomationElement root, string token, Uri url,
        Composer composer, Prompt prompt, Draft draft, SendAttempt attempt)
    {
        if (draft == Draft.Empty)
        {
            Submitted.Add(token);
            SendAttempts.Remove(token);
            DraftInputs.Remove(token);
            Status("Museに依頼しました。ZEN Study側の結果を待っています。");
            return;
        }
        if (Native.MouseButtonDown() || Environment.TickCount64 - attempt.StartedAt < 4500) return;
        if (attempt.Method != SendMethod.Click && ReadVerifiedDraft(window, composer, prompt) == Draft.Ours
            && FindSendButton(composer.Panel, composer.Element) is not null
            && ClickSend(window, root, token, url, prompt)) return;
        Status("Museの送信を確認できません。入力欄と青い送信ボタンを確認してください。");
    }

    private static bool ClickSend(IntPtr window, AutomationElement root, string token, Uri url, Prompt prompt)
    {
        if (Native.MouseButtonDown() || !Native.TryActivate(window) || !StillOnTest(window, root, token, url)) return false;
        var composer = FindComposer(root);
        if (composer is null || ReadVerifiedDraft(window, composer, prompt) != Draft.Ours) return false;
        var send = FindSendButton(composer.Panel, composer.Element);
        if (send is null) return false;
        var bounds = send.Current.BoundingRectangle;
        var point = send.TryGetClickablePoint(out var clickable)
            ? clickable : new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
        if (!IsWithin(AutomationElement.FromPoint(point), send)
            || !StillOnTest(window, root, token, url)) return false;
        if (!Native.Click(window, point)) return false;
        SendAttempts[token] = new(SendMethod.Click, Environment.TickCount64);
        Status("Museの送信ボタンをクリックしました。");
        return true;
    }

    private static bool FocusComposer(IntPtr window, AutomationElement root, string token, Uri url,
        AutomationElement composer)
    {
        if (Native.MouseButtonDown()) return false;
        if (!Native.TryActivate(window))
        {
            Status("Windowsがブラウザーの前面化を許可しませんでした。対象のブラウザーを選んでください。");
            return false;
        }
        if (Native.MouseButtonDown() || !StillOnTest(window, root, token, url)) return false;
        if (!IsWithin(AutomationElement.FocusedElement, composer))
        {
            composer.SetFocus();
            Thread.Sleep(100);
        }
        return Native.GetForegroundWindow() == window && !Native.MouseButtonDown() && StillOnTest(window, root, token, url)
            && IsWithin(AutomationElement.FocusedElement, composer);
    }

    private static void Status(string text)
    {
        if (text == previousStatus) return;
        previousStatus = text;
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {text}");
    }

    private static Uri? ReadAddress(AutomationElement root, string id, bool report)
    {
        var browser = root.Current.BoundingRectangle;
        return Elements(root, ControlType.Edit)
            .Where(element =>
            {
                var info = element.Current;
                var rect = info.BoundingRectangle;
                return !info.IsOffscreen && !rect.IsEmpty && rect.Top < browser.Top + 130
                    && rect.Left < browser.Left + browser.Width * 0.65;
            })
            .Select(element => VerifyMaterialUrl(ReadText(element), id, report))
            .FirstOrDefault(url => url is not null);
    }

    private static Uri? VerifyMaterialUrl(string? address, string id, bool report)
    {
        var value = address?.Trim();
        if (string.IsNullOrEmpty(value)) return null;
        if (!value.Contains("://", StringComparison.Ordinal)) value = "https://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
            || url.Host != "www.nnn.ed.nico" || !url.IsDefaultPort || url.UserInfo.Length != 0)
            return null;
        var match = MaterialPath.Match(url.AbsolutePath);
        return match.Success && match.Groups["id"].Value == id
            && match.Groups["type"].Value.EndsWith("report", StringComparison.Ordinal) == report
            ? new Uri(url.GetLeftPart(UriPartial.Path))
            : null;
    }

    private static bool StillOnTest(IntPtr window, AutomationElement root, string token, Uri url)
    {
        var match = RequestMarker.Match(Native.Title(window));
        return match.Success && match.Groups["token"].Value == token
            && ReadAddress(root, match.Groups["id"].Value, match.Groups["report"].Success) == url;
    }

    private sealed record Composer(AutomationElement Panel, AutomationElement Element);

    private static Composer? FindComposer(AutomationElement root)
    {
        var browser = root.Current.BoundingRectangle;
        var matches = new List<Composer>();
        var panels = Elements(root, ControlType.Document)
            .Concat(Elements(root, ControlType.Group))
            .Concat(Elements(root, ControlType.Pane))
            .Where(document =>
        {
            var info = document.Current;
            var bounds = info.BoundingRectangle;
            if (info.IsOffscreen || bounds.IsEmpty || bounds.Left < browser.Left + browser.Width * 0.35)
                return false;
            var name = Compact(info.Name);
            if (name is "Muse chat" or "Museチャット" or "Muse チャット") return true;
            if (info.ControlType != ControlType.Document) return false;
            var value = ReadText(document);
            return (Uri.TryCreate(value, UriKind.Absolute, out var docUrl)
                    && ((docUrl.Scheme == "chrome-extension" && docUrl.Host == MuseExtension)
                        || (docUrl.Scheme == "https" && MuseHosts.Contains(docUrl.Host))));
        });
        foreach (var panel in panels)
        {
            foreach (var edit in Elements(panel, ControlType.Edit))
            {
                var info = edit.Current;
                if (!IsUsable(edit) || !info.IsKeyboardFocusable) continue;
                var isNamedComposer = MuseComposerName.IsMatch(Compact(info.Name));
                var isUnnamedComposer = string.IsNullOrWhiteSpace(info.Name)
                    && edit.TryGetCurrentPattern(TextPattern.Pattern, out _);
                if ((!isNamedComposer && !isUnnamedComposer)
                    || edit.Current.BoundingRectangle.Top < panel.Current.BoundingRectangle.Bottom -
                       Math.Max(220, panel.Current.BoundingRectangle.Height * 0.33)) continue;
                if (matches.All(item => !SameElement(item.Element, edit))) matches.Add(new(panel, edit));
            }
        }
        return matches.Count == 1 ? matches[0] : null;
    }

    private static AutomationElement? FindControlTab(AutomationElement panel, AutomationElement composer) =>
        NearbyControls(panel, composer, ControlType.Button)
            .Concat(NearbyControls(panel, composer, ControlType.Hyperlink)).FirstOrDefault(element =>
        {
            var name = Compact(element.Current.Name);
            return name == "Museにこのタブを操作してもらう"
                || name == "Let Muse control this tab" || name == "Have Muse take control of this tab";
        });

    private static AutomationElement? FindSendButton(AutomationElement panel, AutomationElement composer)
    {
        var editorBounds = composer.Current.BoundingRectangle;
        var panelBounds = panel.Current.BoundingRectangle;
        var buttons = Elements(panel, ControlType.Button).Where(element => IsUsable(element)
            && IsInSendArea(element.Current.BoundingRectangle, editorBounds, panelBounds)).ToArray();
        var matches = buttons.Where(element =>
        {
            var info = element.Current;
            return SendButtonName.IsMatch(Compact(info.Name)) || SendButtonName.IsMatch(Compact(info.HelpText))
                || info.AutomationId is "send" or "send-button" or "send-message" or "composer-send-button";
        }).Take(2).ToArray();
        if (matches.Length != 0) return matches.Length == 1 ? matches[0] : null;

        var microphones = buttons.Where(button => MicrophoneName.IsMatch(
            button.Current.Name + " " + button.Current.HelpText)).ToArray();
        if (microphones.Length != 1) return null;
        var microphone = microphones[0].Current.BoundingRectangle;
        var iconButtons = buttons.Where(button => string.IsNullOrWhiteSpace(button.Current.Name)
            && string.IsNullOrWhiteSpace(button.Current.HelpText)
            && IsBesideMicrophone(button.Current.BoundingRectangle, microphone, panelBounds)).Take(2).ToArray();
        return iconButtons.Length == 1 ? iconButtons[0] : null;
    }

    private static bool IsInSendArea(Rect button, Rect editor, Rect panel) =>
        !button.IsEmpty && !editor.IsEmpty && !panel.IsEmpty
        && button.Left >= editor.Left - 20 && panel.Contains(button)
        && button.Bottom >= editor.Bottom - 70 && button.Top <= editor.Bottom + 80;

    private static bool IsBesideMicrophone(Rect button, Rect microphone, Rect panel) =>
        button.Left >= microphone.Right - 3 && button.Left - microphone.Right < 55
        && Math.Abs((button.Top + button.Bottom) - (microphone.Top + microphone.Bottom)) <= 26
        && panel.Right - button.Right <= 58 && panel.Bottom - button.Bottom <= 70
        && button.Width is >= 12 and <= 68 && button.Height is >= 12 and <= 68;

    private static IEnumerable<AutomationElement> NearbyControls(
        AutomationElement panel, AutomationElement composer, ControlType type) =>
        Elements(panel, type).Where(element => IsUsable(element)
            && Math.Abs(element.Current.BoundingRectangle.Top - composer.Current.BoundingRectangle.Top) <= 155);

    private static IEnumerable<AutomationElement> Elements(AutomationElement ancestor, ControlType type) =>
        ancestor.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, type))
            .Cast<AutomationElement>();

    private static bool IsUsable(AutomationElement element)
    {
        var info = element.Current;
        return !info.IsOffscreen && info.IsEnabled && !info.BoundingRectangle.IsEmpty;
    }

    private static bool IsWithin(AutomationElement? element, AutomationElement ancestor)
    {
        for (var depth = 0; element is not null && depth < 12; depth++)
        {
            if (SameElement(element, ancestor)) return true;
            element = TreeWalker.RawViewWalker.GetParent(element);
        }
        return false;
    }

    private static bool SameElement(AutomationElement? left, AutomationElement right) =>
        left is not null && left.GetRuntimeId().SequenceEqual(right.GetRuntimeId());

    private static string? ReadText(AutomationElement element)
    {
        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var value))
            return ((ValuePattern)value).Current.Value;
        if (element.TryGetCurrentPattern(TextPattern.Pattern, out var text))
            return ((TextPattern)text).DocumentRange.GetText(2048);
        return null;
    }

    private static Draft ReadDraft(AutomationElement element, Prompt prompt, bool interrupted = false)
    {
        var values = new List<string>();
        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var value))
            values.Add(((ValuePattern)value).Current.Value);
        if (element.TryGetCurrentPattern(TextPattern.Pattern, out var text))
            values.Add(((TextPattern)text).DocumentRange.GetText(4096));
        return RecognizeDraft(values, element.Current.Name, prompt, interrupted);
    }

    private static Draft ReadVerifiedDraft(IntPtr window, Composer composer, Prompt prompt, bool allowCopy = true,
        bool interrupted = false)
    {
        var draft = ReadDraft(composer.Element, prompt, interrupted);
        if (draft is Draft.Ours or Draft.Legacy
            || (!allowCopy && draft != Draft.Partial)
            || !CanUseComposer(window, composer)) return draft;
        return Native.TryCopyEditor(window, () => CanUseComposer(window, composer), out var copied)
            ? RecognizeDraft([copied], composer.Element.Current.Name, prompt, interrupted) : draft;
    }

    private static bool CanPrepare(Draft draft) => draft is Draft.Empty or Draft.Legacy or Draft.Partial;

    private static bool IsStopTask(string name) =>
        name is "タスクを停止" or "タスクを停止する" or "Stop task" or "Stop the task";

    private static Draft RecognizeDraft(IEnumerable<string> readings, string name, Prompt prompt, bool interrupted = false)
    {
        var values = readings.ToArray();
        if (values.Length == 0) return Draft.Unknown;
        var keys = values.Select(PromptKey).ToArray();
        var current = PromptKey(prompt.Current);
        var hasCurrent = keys.Contains(current);
        var hasLegacy = prompt.OlderTexts.Any(text => keys.Contains(PromptKey(text)));
        if (hasCurrent && hasLegacy) return Draft.Unknown;
        if (hasCurrent) return Draft.Ours;
        if (hasLegacy) return Draft.Legacy;
        var entered = values.Select((value, index) => (Text: Compact(value), Key: keys[index]))
            .Where(value => value.Key.Length != 0 && (!MuseComposerName.IsMatch(value.Text)
                || (!string.IsNullOrWhiteSpace(name) && !MuseComposerName.IsMatch(Compact(name)))))
            .ToArray();
        if (entered.Length == 0) return Draft.Empty;
        // A long exact prefix can be left by a truncated typing operation.
        var minimumPrefixLength = interrupted ? 1 : 24;
        return entered.All(value => value.Key.Length >= minimumPrefixLength
                && current.StartsWith(value.Key, StringComparison.Ordinal))
            ? Draft.Partial : Draft.Other;
    }

    private static string PromptKey(string? text) => string.Concat((text ?? "").Where(character =>
        !char.IsWhiteSpace(character) && char.GetUnicodeCategory(character) != System.Globalization.UnicodeCategory.Format
        && character != '\uFFFC'));

    private static string Compact(string? text) =>
        Regex.Replace((text ?? "").Replace("\u200B", "").Replace("\uFEFF", "").Trim(), @"\s+", " ");

    private const string CurrentTabInstructions =
        "Museのサイドパネルで選択されている、いま開いているZEN Studyのタブをそのまま操作してください。"
        + "新しいタブやウィンドウを開いたり、別のタブに切り替えたり、同じページを開き直したりしないでください。";

    private const string ReportInstructions =
        "いま表示されているレポートの設問を解き、形式や文字数の指定に合わせてすべての回答を同じ画面に入力し、提出してください。"
        + "答え合わせや提出内容の確認が必要な場合は、提出完了まで同じ画面の手順に従ってください。"
        + "すでに提出済みなら再提出せずに終了してください。提出完了または採点待ちが表示されたらそこで止め、別の教材や次のページには進まないでください。"
        + "現在のタブで対象のレポートを操作できない場合は、理由を伝えて止まってください。";

    private const string QuizInstructions =
        "そのタブに表示されている確認テストだけを解き、同じ画面に入力して「答え合わせ」を押してください。"
        + "結果が表示されたら、正誤にかかわらず作業を終了してください。別の教材や次のページには進まないでください。"
        + "いまのタブを操作できない場合や、確認テストが表示されていない場合は、理由を伝えて止まってください。";

    private static Prompt BuildPrompts(Uri verifiedUrl, bool report, string title = "")
    {
        var material = MaterialPath.Match(verifiedUrl.AbsolutePath);
        var id = material.Groups["id"].Value;
        var kind = report ? "レポート" : "確認テスト";
        var name = Regex.Replace(Compact(title), @"(?:https?://|www\.)\S+", "", RegexOptions.IgnoreCase).Trim();
        var target = name.Length == 0 ? kind : $"{kind}「{name}」";
        var header = $"新規依頼です。前の作業への返信ではありません。対象は{target}（教材番号 {id}）です。"
            + "いま開いているZEN Studyのタブをブラウザーで読み取り直し、教材名と、読める場合はアドレス末尾の番号を照合してください。"
            + "チャット履歴や前の作業を根拠にせず、今の画面で確認してください。対象を確認できなければ、前回の結果を返さず、見えている教材名を伝えて止まってください。"
            + "新しいタブを開いたり、別タブや別教材へ移動したり、同じページを開き直したりしないでください。";
        var actions = report ? ReportInstructions : QuizInstructions;
        var previous = CurrentTabInstructions + actions;
        if (report)
        {
            return new(header + "一致したら全問を解き、指定形式・文字数に従って入力し、この画面で提出してください。"
                + "必要な確認手順を経て、提出完了や採点待ちが表示されたら終了してください。既に提出済みなら再提出せず終了してください。",
                [previous]);
        }

        var oldest = $"いま開いているこのZEN Studyの確認テストを解いて入力して答え合わせをして。対象は {verifiedUrl.AbsoluteUri} です。"
            + " このURLの確認テストだけを操作してください。答え合わせの結果が表示されたらそこで作業を終了してください。"
            + " 別の教材や次のページに移動しないでください。対象の画面を操作できない場合は、理由を知らせて止まってください。";
        return new(header + "一致したら今の設問を解き、同じ画面に入力して「答え合わせ」を押し、結果が表示されたら終了してください。",
            [previous, oldest]);
    }

    private static int SelfTest()
    {
        const string quiz = "1001";
        const string correct = "https://www.nnn.ed.nico/courses/100/chapters/20/evaluation_test/1001";
        var expected = new Uri(correct);
        var cases = new (string, bool)[]
        {
            (correct, true), (correct["https://".Length..], true),
            (correct + "?example=private#example", true),
            (correct.Replace("1001", "1002"), false),
            (correct.Replace("evaluation_test", "movie"), false),
            (correct.Replace("https:", "http:"), false),
            (correct.Replace("nnn.ed.nico", "nnn.ed.nico.example.org"), false),
            (correct.Replace("www.nnn.ed.nico", "example@www.nnn.ed.nico"), false),
            (correct.Replace("www.nnn.ed.nico", "www.nnn.ed.nico:8443"), false),
        };
        var prompt = BuildPrompts(expected, report: false);
        var reportUrl = new Uri(correct.Replace("evaluation_test", "evaluation_report"));
        var reportPrompt = BuildPrompts(reportUrl, report: true, "選択・記述式レポート");
        var nextReportPrompt = BuildPrompts(new Uri(reportUrl.AbsoluteUri.Replace("1001", "1002")),
            report: true, "論述式レポート");
        var wrapped = string.Join("\r\n", prompt.Current.Chunk(19).Select(chunk => new string(chunk))) + "\u200B";
        var legacy = prompt.OlderTexts[1];
        var legacyWrapped = string.Join("\r\n", legacy.Chunk(19).Select(chunk => new string(chunk)));
        var panel = new Rect(1154, 95, 420, 914);
        var editor = new Rect(1190, 799, 287, 184);
        var checks = new (string Name, bool Passed)[]
        {
            ("request marker", RequestMarker.IsMatch("[AUTO-ZENSTUDY:1001:0123456789abcdef0123456789abcdef] test")),
            ("report request marker", RequestMarker.Match("[AUTO-ZENSTUDY:report:1001:0123456789abcdef0123456789abcdef] report").Groups["report"].Success),
            ("material title in request", RequestMarker.Match("[AUTO-ZENSTUDY:report:1001:0123456789abcdef0123456789abcdef] [教材:論述式レポート] chapter").Groups["title"].Value == "論述式レポート"),
            ("reject malformed marker", !RequestMarker.IsMatch("[AUTO-ZENSTUDY:1001:wrong] test")),
            ("submitted prompt omits URL", !prompt.Current.Contains("://") && !prompt.Current.Contains("nnn.ed.nico")),
            ("prompt binds current tab", prompt.Current.Contains("いま開いているZEN Studyのタブ")
                && prompt.Current.Contains("同じページを開き直したりしない")),
            ("legacy prompt includes verified URL", legacy.Contains(correct)),
            ("report must be submitted in current tab", reportPrompt.Current.Contains("提出してください")
                && reportPrompt.Current.Contains("いま開いているZEN Studyのタブ") && !reportPrompt.Current.Contains("://")),
            ("report and quiz prompts differ", RecognizeDraft([prompt.Current], "", reportPrompt) == Draft.Other),
            ("consecutive reports have different requests", reportPrompt.Current != nextReportPrompt.Current
                && reportPrompt.Current.Contains("選択・記述式レポート") && reportPrompt.Current.Contains("教材番号 1001")
                && nextReportPrompt.Current.Contains("論述式レポート") && nextReportPrompt.Current.Contains("教材番号 1002")),
            ("reports instruct fresh browser reading", reportPrompt.Current.Contains("タブをブラウザーで読み取り直し")
                && reportPrompt.Current.Contains("前回の結果を返さず")),
            ("previous report prompt can be replaced", RecognizeDraft([reportPrompt.OlderTexts[0]], "", reportPrompt) == Draft.Legacy),
            ("different report draft cannot be sent", RecognizeDraft([reportPrompt.Current], "", nextReportPrompt) == Draft.Other),
            ("empty report window", RecognizeDraft([""], "", reportPrompt) == Draft.Empty),
            ("report matches its marker", VerifyMaterialUrl(reportUrl.AbsoluteUri, quiz, report: true) == reportUrl),
            ("essay reports supported", VerifyMaterialUrl(correct.Replace("evaluation_test", "essay_report"), quiz, report: true) is not null),
            ("essay quizzes supported", VerifyMaterialUrl(correct.Replace("evaluation_test", "essay_test"), quiz, report: false) is not null),
            ("reply composer recognized", RecognizeDraft(["返信"], "", prompt) == Draft.Empty),
            ("typed prefix is recoverable", RecognizeDraft([prompt.Current[..60]], "", prompt) == Draft.Partial),
            ("uninterrupted short text is preserved", RecognizeDraft([prompt.Current[..6]], "", prompt) == Draft.Other),
            ("interrupted input can recover a short prefix",
                RecognizeDraft([prompt.Current[..6]], "", prompt, interrupted: true) == Draft.Partial),
            ("interrupted input preserves an unrelated draft",
                RecognizeDraft(["ユーザーの下書き"], "", prompt, interrupted: true) == Draft.Other),
            ("interrupted input can send a full draft",
                RecognizeDraft([prompt.Current], "", prompt, interrupted: true) == Draft.Ours),
            ("editor guards block text, paste, copy, and send when the editor is unfocused",
                !Native.TypeText(IntPtr.Zero, "sample", false, () => false)
                && !Native.TryPaste(IntPtr.Zero, "sample", false, () => false)
                && !Native.TryCopyEditor(IntPtr.Zero, () => false, out _)
                && !Native.PressEnter(IntPtr.Zero, () => false)),
            ("user-edited prefix is preserved", RecognizeDraft([prompt.Current[..60] + "追記"], "", prompt) == Draft.Other),
            ("recent work distinguished from send buttons", IsStopTask("タスクを停止") && !IsStopTask("送信")),
            ("report pages cannot use a quiz marker", VerifyMaterialUrl(reportUrl.AbsoluteUri, quiz, report: false) is null),
            ("quiz pages cannot use a report marker", VerifyMaterialUrl(correct, quiz, report: true) is null),
            ("composer localization", MuseComposerName.IsMatch("メッセージ")),
            ("wrapped draft", RecognizeDraft(["", wrapped], "メッセージ", prompt) == Draft.Ours),
            ("inline object in wrapped draft", RecognizeDraft(["\uFFFC" + wrapped], "", prompt) == Draft.Ours),
            ("empty composer", RecognizeDraft(["", "メッセージ"], "メッセージ", prompt) == Draft.Empty),
            ("unrelated draft", RecognizeDraft(["", "別の下書き"], "メッセージ", prompt) == Draft.Other),
            ("legacy draft for verified quiz", RecognizeDraft(["", legacyWrapped], "", prompt) == Draft.Legacy),
            ("legacy draft for different quiz", RecognizeDraft([legacy.Replace("1001", "1002")], "", prompt) == Draft.Other),
            ("disagreeing draft readings", RecognizeDraft([prompt.Current, legacy], "", prompt) == Draft.Unknown),
            ("unreadable draft", RecognizeDraft([], "", prompt) == Draft.Unknown),
            ("one request in the background", SelectWindow((IntPtr)50, [(IntPtr)7]) == (IntPtr)7),
            ("multiple background requests", SelectWindow((IntPtr)50, [(IntPtr)7, (IntPtr)8]) == IntPtr.Zero),
            ("prefer foreground request", SelectWindow((IntPtr)8, [(IntPtr)7, (IntPtr)8]) == (IntPtr)8),
            ("send below tall composer", IsInSendArea(new Rect(1528, 964, 24, 24), editor, panel)),
            ("exclude top toolbar", !IsInSendArea(new Rect(1528, 120, 24, 24), editor, panel)),
            ("exclude ZEN controls", !IsInSendArea(new Rect(799, 964, 24, 24), editor, panel)),
            ("unnamed icon beside microphone", IsBesideMicrophone(new Rect(1528, 964, 24, 24),
                new Rect(1502, 965, 22, 22), panel)),
            ("exclude icon on different row", !IsBesideMicrophone(new Rect(1528, 920, 24, 24),
                new Rect(1502, 965, 22, 22), panel)),
            ("localized send names", SendButtonName.IsMatch("メッセージを送信 (Enter)") && SendButtonName.IsMatch("Send message")),
            ("exclude other actions", !SendButtonName.IsMatch("音声入力") && !SendButtonName.IsMatch("再送信")),
        };
        var failures = checks.Concat(cases.Select(item =>
            (Name: "URL check " + item.Item1,
             Passed: item.Item2 ? VerifyMaterialUrl(item.Item1, quiz, report: false) == expected
                 : VerifyMaterialUrl(item.Item1, quiz, report: false) is null)))
            .Where(check => !check.Passed).Select(check => check.Name).ToArray();
        if (failures.Length != 0)
        {
            Console.WriteLine("Failed: " + string.Join(", ", failures));
            return 1;
        }
        Console.WriteLine($"{cases.Length + checks.Length} checks passed.");
        return 0;
    }
}

internal static class Native
{
    private static readonly HashSet<string> PlainClipboardFormats = new(StringComparer.Ordinal)
    {
        DataFormats.Text, DataFormats.UnicodeText, DataFormats.OemText, DataFormats.StringFormat, DataFormats.Locale,
    };

    private delegate bool WindowCallback(IntPtr window, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    internal static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int count);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] input, int size);

    [DllImport("user32.dll")]
    private static extern bool GetPhysicalCursorPos(out ScreenPoint point);

    [DllImport("user32.dll")]
    private static extern bool SetPhysicalCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPhysicalPoint(ScreenPoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    internal static IntPtr[] VisibleWindows()
    {
        var result = new List<IntPtr>();
        EnumWindows((window, _) =>
        {
            if (IsWindowVisible(window)) result.Add(window);
            return true;
        }, IntPtr.Zero);
        return [.. result];
    }

    internal static bool TryActivate(IntPtr window)
    {
        if (GetForegroundWindow() == window && !IsIconic(window)) return true;
        if (IsIconic(window)) ShowWindowAsync(window, 9);
        SetForegroundWindow(window);
        for (var i = 0; i < 4; i++)
        {
            if (GetForegroundWindow() == window && !IsIconic(window)) return true;
            Thread.Sleep(75);
        }
        return false;
    }

    internal static string Title(IntPtr window)
    {
        var text = new StringBuilder(512);
        GetWindowText(window, text, text.Capacity);
        return text.ToString();
    }

    internal static bool MouseButtonDown() =>
        GetAsyncKeyState(0x01) < 0 || GetAsyncKeyState(0x02) < 0 || GetAsyncKeyState(0x04) < 0
        || GetAsyncKeyState(0x05) < 0 || GetAsyncKeyState(0x06) < 0;

    private static bool CanDispatch(IntPtr window, Func<bool> editorReady) =>
        editorReady() && GetForegroundWindow() == window && !MouseButtonDown()
        && GetAsyncKeyState(0x10) >= 0 && GetAsyncKeyState(0x11) >= 0 && GetAsyncKeyState(0x12) >= 0;

    internal static bool TypeText(IntPtr window, string text, bool replace, Func<bool> editorReady)
    {
        var characters = text.SelectMany(character => Key(0, character, 0x0004));
        Input[] selectAll =
        [
            KeyboardEvent(0x11, 0, 0), .. Key(0x41, 0, 0), KeyboardEvent(0x11, 0, 0x0002),
        ];
        var input = (replace ? selectAll.Concat(characters) : characters).ToArray();
        return CanDispatch(window, editorReady)
            && SendInput((uint)input.Length, input, Marshal.SizeOf<Input>()) == input.Length;
    }

    internal static bool TryPaste(IntPtr window, string text, bool replace, Func<bool> editorReady)
    {
        if (!CanDispatch(window, editorReady) || !TryReadPlainClipboard(out var original, out _)) return false;
        uint owned = 0;
        try
        {
            Clipboard.SetText(text, TextDataFormat.UnicodeText);
            owned = GetClipboardSequenceNumber();
            if (!SendCtrlKeys(window, replace ? [0x41, 0x56] : [0x56], editorReady)) return false;
            Thread.Sleep(250);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
        finally
        {
            RestoreClipboard(original, owned);
        }
    }

    internal static bool TryCopyEditor(IntPtr window, Func<bool> editorReady, out string text)
    {
        text = "";
        if (!CanDispatch(window, editorReady) || !TryReadPlainClipboard(out var original, out var before)
            || !SendCtrlKeys(window, [0x41, 0x43], editorReady)) return false;
        uint copied = 0;
        try
        {
            Thread.Sleep(200);
            copied = GetClipboardSequenceNumber();
            if (!CanDispatch(window, editorReady)) return false;
            text = Clipboard.GetText(TextDataFormat.UnicodeText);
            copied = GetClipboardSequenceNumber();
            return text.Length != 0 && copied != before;
        }
        catch (ExternalException)
        {
            return false;
        }
        finally
        {
            try
            {
                if (CanDispatch(window, editorReady))
                {
                    var right = Key(0x27, 0, 0);
                    SendInput((uint)right.Length, right, Marshal.SizeOf<Input>());
                }
            }
            finally
            {
                if (copied != before) RestoreClipboard(original, copied);
            }
        }
    }

    private static bool TryReadPlainClipboard(out string? original, out uint sequence)
    {
        original = null;
        sequence = GetClipboardSequenceNumber();
        try
        {
            var data = Clipboard.GetDataObject();
            var formats = data?.GetFormats(false) ?? [];
            if (formats.Any(format => !PlainClipboardFormats.Contains(format))) return false;
            if (formats.Length != 0)
            {
                original = data?.GetData(DataFormats.UnicodeText) as string;
                if (original is null) return false;
            }
            return sequence == GetClipboardSequenceNumber();
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    private static void RestoreClipboard(string? original, uint owned)
    {
        if (owned == 0 || GetClipboardSequenceNumber() != owned) return;
        try
        {
            if (string.IsNullOrEmpty(original)) Clipboard.Clear();
            else Clipboard.SetText(original, TextDataFormat.UnicodeText);
        }
        catch (ExternalException)
        {
            // The clipboard may be locked by another application.
        }
    }

    private static bool SendCtrlKeys(IntPtr window, ushort[] keys, Func<bool> editorReady)
    {
        Input[] input = [KeyboardEvent(0x11, 0, 0), .. keys.SelectMany(key => Key(key, 0, 0)),
            KeyboardEvent(0x11, 0, 0x0002)];
        return CanDispatch(window, editorReady)
            && SendInput((uint)input.Length, input, Marshal.SizeOf<Input>()) == input.Length;
    }

    internal static bool PressEnter(IntPtr window, Func<bool> editorReady)
    {
        var input = Key(0x0D, 0, 0);
        return CanDispatch(window, editorReady)
            && SendInput((uint)input.Length, input, Marshal.SizeOf<Input>()) == input.Length;
    }

    internal static bool Click(IntPtr window, Point coordinate)
    {
        var target = new ScreenPoint { X = (int)Math.Round(coordinate.X), Y = (int)Math.Round(coordinate.Y) };
        if (GetForegroundWindow() != window || GetAncestor(WindowFromPhysicalPoint(target), 2) != window
            || MouseButtonDown() || !GetPhysicalCursorPos(out var previous)
            || !SetPhysicalCursorPos(target.X, target.Y)) return false;
        try
        {
            if (GetForegroundWindow() != window || MouseButtonDown() || !GetPhysicalCursorPos(out var current)
                || current.X != target.X || current.Y != target.Y) return false;
            Input[] input =
            [
                new() { Data = new() { Mouse = new() { Flags = 0x0002 } } },
                new() { Data = new() { Mouse = new() { Flags = 0x0004 } } },
            ];
            var sent = SendInput((uint)input.Length, input, Marshal.SizeOf<Input>());
            if (sent == 1) SendInput(1, [input[1]], Marshal.SizeOf<Input>());
            if (sent > 0) Thread.Sleep(70);
            return sent == input.Length;
        }
        finally
        {
            if (GetPhysicalCursorPos(out var current) && current.X == target.X && current.Y == target.Y)
                SetPhysicalCursorPos(previous.X, previous.Y);
        }
    }

    private static Input[] Key(ushort virtualKey, ushort scan, uint flags) =>
    [
        KeyboardEvent(virtualKey, scan, flags), KeyboardEvent(virtualKey, scan, flags | 0x0002),
    ];

    private static Input KeyboardEvent(ushort virtualKey, ushort scan, uint flags) =>
        new() { Type = 1, Data = new() { Keyboard = new() { VirtualKey = virtualKey, Scan = scan, Flags = flags } } };

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        [FieldOffset(0)] public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X;
        public int Y;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScreenPoint
    {
        public int X;
        public int Y;
    }
}
