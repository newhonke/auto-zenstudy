// ==UserScript==
// @name         auto zenstudy
// @namespace    auto-zenstudy
// @version      1.0.0
// @description  同じ章の動画を順に進め、確認テストとレポートをMuseに渡す
// @match        https://www.nnn.ed.nico/courses/*/chapters/*/*
// @grant        none
// @noframes
// @run-at       document-idle
// ==/UserScript==

(() => {
  'use strict';

  if (window !== window.top) return;
  const origin = location.origin;
  const storeKey = 'auto-zenstudy-v1';
  const listSelector = 'ul[aria-label="必修教材リスト"]';
  const reportListSelector = 'ul[aria-label="レポートリスト"]';
  const assessmentStatusIcon = 'svg[viewBox="0 0 24 24"] path[d*="M12 4.5c-3 0-4.772"]';
  const passedIconColor = /^(?:#0bb776|rgb\(11,\s*183,\s*118\))$/i;
  const receiptPattern = /^(?:(?:(?:この)?レポート\s*(?:を|は|の)?\s*)?(?:提出済み?|提出完了|提出(?:が|を)完了しました|提出しました|提出されました)|(?:採点|添削)(?:待ち|中))(?:です|しました)?(?=$|[\s。(:])/;
  const submitPattern = /^(?:(?:この)?レポート|回答|解答)?(?:を)?\s*提出(?:する|します)?$/;
  const markerPattern = /^\[AUTO-ZENSTUDY:(?:report:)?\d+:[a-f0-9]{32}\](?: \[教材:[^\[\]\r\n]{1,90}\])?\s*/;
  const normalize = (text) => (text || '').normalize('NFKC').replace(/\s+/g, ' ').trim();
  const newId = () => crypto.randomUUID().replaceAll('-', '');

  const drawerStyle = document.createElement('style');
  drawerStyle.textContent = `
    html[data-auto-zenstudy-running] [role="dialog"][aria-label="教材モーダル"] >
      :is(.sc-1cnnv94-1, div:has(> div > [aria-label="閉じる"]):has(
        > div > [aria-label="拡大する"][aria-expanded="false"],
        > div > [aria-label="縮小する"][aria-expanded="true"]
      )) {
      display: none !important;
    }
  `;
  (document.head || document.documentElement).append(drawerStyle);

  function route(path) {
    const match = /^\/courses\/(\d+)\/chapters\/(\d+)\/(movie|evaluation_test|essay_test|evaluation_report|essay_report|report)\/(\d+)\/?$/.exec(path);
    if (!match) return null;
    const material = match[3];
    const kind = material.endsWith('report') ? 'report' : material === 'movie' ? 'movie' : 'evaluation_test';
    return { chapter: match.slice(1, 3).join('/'), kind, material, id: match[4] };
  }

  function visible(element) {
    return element?.isConnected && element.getClientRects().length > 0
      && element.ownerDocument.defaultView.getComputedStyle(element).visibility === 'visible';
  }

  function materialFrames() {
    return [...document.querySelectorAll('iframe[title="教材"]')].filter(visible);
  }

  function contentDocument(reportSource) {
    const frames = materialFrames();
    if (!frames.length) return document;
    if (frames.length !== 1) return null;
    const frame = frames[0];
    const child = frame.contentDocument;
    if (!child?.body || child === previousFrameDocument || frame.src === state?.previousFrameSource) return null;
    const source = new URL(frame.src);
    const loaded = new URL(child.URL);
    return source.origin === origin && loaded.origin === origin
      && (source.pathname === loaded.pathname
        || (source.href === reportSource && loaded.pathname.startsWith('/contents/'))) ? child : null;
  }

  function mainVideo(doc) {
    const videos = [...(doc?.querySelectorAll('video') ?? [])].filter(visible);
    return videos.length === 1 ? videos[0] : null;
  }

  const attempted = new WeakMap();
  const bound = new WeakSet();
  function play(video, key) {
    if (!video || video.ended || attempted.get(video) === key) return;
    attempted.set(video, key);
    if (video.paused) video.play().catch(() => {
      console.info('[auto zenstudy] 自動再生が許可されませんでした。動画の再生ボタンを押してください。');
    });
  }

  function restore() {
    try {
      return JSON.parse(sessionStorage.getItem(storeKey));
    } catch {
      return null;
    }
  }

  let state = restore();
  document.documentElement.toggleAttribute('data-auto-zenstudy-running', !!state);
  let status = '停止中';
  let statusNode;
  let toggle;
  let routeSeen = location.pathname;
  let routeSince = Date.now();
  let activeVideo;
  let previousFrameDocument;

  function save() {
    if (state) sessionStorage.setItem(storeKey, JSON.stringify(state));
    else sessionStorage.removeItem(storeKey);
    document.documentElement.toggleAttribute('data-auto-zenstudy-running', !!state);
  }

  function update(message) {
    if (message) status = message;
    if (!statusNode) return;
    statusNode.textContent = status;
    toggle.textContent = state ? '停止' : '開始';
  }

  function clearMarker() {
    const title = document.title.replace(markerPattern, '');
    if (title !== document.title) document.title = title;
  }

  function stop(reason) {
    state = null;
    save();
    clearMarker();
    update(reason);
  }

  function start() {
    const current = route(location.pathname);
    if (!current) return;
    previousFrameDocument = null;
    state = {
      chapter: current.chapter,
      path: location.pathname,
      entry: newId(),
      pending: null,
      request: null,
      endedAt: 0,
      readyAt: 0,
    };
    routeSince = Date.now();
    save();
    update('教材を確認しています');
  }

  function mount() {
    const host = document.createElement('div');
    const ui = host.attachShadow({ mode: 'closed' });
    const style = document.createElement('style');
    style.textContent = `
      :host { position: fixed; z-index: 2147483645; right: 16px; top: 54px; }
      div { display: flex; align-items: center; gap: 8px; padding: 7px 9px;
        background: #15221b; color: white; border-radius: 8px; box-shadow: 0 2px 10px #0004;
        font: 12px/1.3 system-ui, sans-serif; max-width: min(380px, 75vw); }
      button { background: #d4f6de; color: #102b19; border: 0; border-radius: 5px;
        padding: 4px 9px; min-width: 45px; font: inherit; cursor: pointer; }
      span { overflow-wrap: anywhere; }
    `;
    const bar = document.createElement('div');
    const label = document.createElement('strong');
    label.textContent = 'auto zenstudy';
    statusNode = document.createElement('span');
    statusNode.setAttribute('role', 'status');
    toggle = document.createElement('button');
    toggle.addEventListener('click', () => state ? stop('停止中') : start());
    bar.append(label, statusNode, toggle);
    ui.append(style, bar);
    document.body.append(host);
    return host;
  }

  function selection(kind) {
    const list = document.querySelector(kind === 'report' ? reportListSelector : listSelector);
    if (!list) return null;
    const row = list.querySelector('[aria-current="true"]')?.closest('li');
    return row?.parentElement === list ? row : null;
  }

  const rowControl = (row) => row.querySelector('button:not([aria-label="VRで見る"]), a[href], [role="button"]:not([aria-label="VRで見る"])');

  function describe(row) {
    const control = rowControl(row);
    const title = normalize(control?.getAttribute('aria-label') || control?.textContent);
    const link = control?.matches('a[href]') ? new URL(control.href) : null;
    const target = link?.origin === origin ? route(link.pathname) : null;
    const hasDuration = [...row.querySelectorAll('span, time, div')].some((element) =>
      !element.childElementCount && /^(?:\d+:)?\d+:\d{2}$/.test(normalize(element.textContent)));
    const kind = row.parentElement?.matches(reportListSelector) ? 'report'
      : target?.kind || (/(?:確認|論述(?:式)?)テスト/.test(title) ? 'evaluation_test' : hasDuration ? 'movie' : null);
    return { control, title, kind, target };
  }

  const rowIndex = (row) => Array.prototype.indexOf.call(row.parentElement.children, row);

  function advance(row, now, since) {
    const inReports = row.parentElement?.matches(reportListSelector);
    const next = row.nextElementSibling || (!inReports && document.querySelector(`${reportListSelector} > li`));
    if (!next || !next.matches('li')) {
      return stop(inReports ? 'この章のレポートの提出を確認しました' : 'この章の最後です');
    }
    const { control, title, kind, target } = describe(next);
    if (!kind) return stop('次の教材の種類を確認できませんでした');
    if (kind === 'report' && control?.matches('a[href]')
        && (target?.kind !== 'report' || target.chapter !== state.chapter)) {
      return stop('同じ章のレポートを確認できませんでした');
    }
    if (!control || !visible(control) || control.closest('[aria-disabled="true"], [inert], :disabled')
        || getComputedStyle(control).pointerEvents === 'none') {
      const label = kind === 'report' ? 'レポート' : '次の教材';
      if (now - since > 45000) return stop(`${label}の解放を確認できませんでした`);
      return update(`${label}の解放を待っています`);
    }
    const [previousFrame] = materialFrames();
    previousFrameDocument = previousFrame?.contentDocument;
    state.pending = { kind, material: target?.material, id: target?.id, title, index: rowIndex(next),
      previousFrameSource: previousFrame?.src, until: now + 12000 };
    save();
    clearMarker();
    update(kind === 'report' ? 'レポートを開いています' : '次の教材を開いています');
    control.click();
  }

  function hasPassedBadge(row) {
    // ZEN Study renders its saved `passed` state as the green question-mark icon.
    const badge = row.querySelector(assessmentStatusIcon);
    return !!badge && (passedIconColor.test(badge.getAttribute('fill'))
      || passedIconColor.test(getComputedStyle(badge).fill));
  }

  function hasResultText(doc, pattern) {
    if (!doc) return false;
    return [...doc.querySelectorAll('span, p, div, strong, h1, h2, h3, [role="status"], [role="alert"]')].some((element) => {
      const text = normalize(element.textContent);
      return text.length < 140 && pattern.test(text) && visible(element)
        && !element.closest(`${listSelector}, ${reportListSelector}`);
    });
  }

  function complete(row, now, message) {
    clearMarker();
    if (!state.readyAt) {
      state.readyAt = now;
      save();
    }
    if (now - state.readyAt >= 3500) advance(row, now, state.readyAt);
    else update(message);
  }

  function requestMuse(current, row, now, status, source) {
    if (!state.request) {
      state.request = { token: newId(), at: now, source };
      save();
    }
    const type = current.kind === 'report' ? 'report:' : '';
    const label = describe(row).title.replace(/[\[\]\p{Cc}\p{Cf}]/gu, ' ').slice(0, 90)
      .replace(/[\uD800-\uDBFF]$/, '').trim();
    const prefix = `[AUTO-ZENSTUDY:${type}${current.id}:${state.request.token}]${label ? ` [教材:${label}]` : ''}`;
    if (document.title !== prefix && !document.title.startsWith(`${prefix} `)) {
      document.title = `${prefix} ${document.title.replace(markerPattern, '')}`;
    }
    update(status);
  }

  function quiz(current, row, now) {
    const doc = contentDocument();
    const passText = /^初回\s*合格\s*\(\s*点数\s*:?\s*\d+\s*\/\s*\d+\s*\)/;
    if (state.readyAt || hasPassedBadge(row) || hasResultText(doc, passText)) {
      return complete(row, now, '合格を確認しました');
    }
    if (state.request && now - state.request.at > 10 * 60 * 1000) {
      return stop('合格結果を確認できませんでした');
    }
    if (!doc) return update(state.request ? '教材一覧に合格が反映されるのを待っています' : '確認テストを読み込んでいます');
    if (!/(?:答え合わせ|問\s*[0-9０-９])/.test(doc.body.innerText)) {
      return update('確認テストの表示を待っています');
    }
    requestMuse(current, row, now, 'Museへの依頼と合格結果を待っています');
  }

  function report(current, row, now) {
    const doc = contentDocument(state.request?.source);
    const hasSubmit = doc && [...doc.querySelectorAll('button, input[type="submit"], [role="button"]')].some((button) =>
      submitPattern.test(normalize(button.textContent || button.value || button.getAttribute('aria-label')))
      && visible(button));
    if (state.readyAt || hasResultText(doc, receiptPattern) || (hasPassedBadge(row) && !hasSubmit)) {
      return complete(row, now, 'レポートの提出を確認しました');
    }
    if (state.request && now - state.request.at > 10 * 60 * 1000) {
      return stop('レポートの提出を確認できませんでした');
    }
    if (!doc) return update(state.request ? 'レポートの提出結果を待っています' : 'レポートを読み込んでいます');
    if (!hasSubmit && !/(?:問\s*[0-9０-９]|レポートを(?:始める|開始する)|答え合わせ)/.test(doc.body.innerText)) {
      return update(state.request ? 'レポートの提出結果を待っています' : 'レポートの問題表示を待っています');
    }
    requestMuse(current, row, now, 'Museへの依頼とレポートの提出結果を待っています',
      doc.defaultView?.frameElement?.src);
  }

  function movie(row, now) {
    if (state.endedAt) {
      if (/視聴済み/.test(row.innerText)) return advance(row, now, state.endedAt);
      if (now - state.endedAt > 45000) return stop('視聴済みの表示を確認できませんでした');
      return update('視聴済みの表示を待っています');
    }
    activeVideo = mainVideo(contentDocument());
    if (activeVideo && !bound.has(activeVideo)) {
      bound.add(activeVideo);
      activeVideo.addEventListener('ended', (event) => {
        if (event.target === activeVideo && activeVideo === mainVideo(contentDocument())) endMovie();
      });
    }
    play(activeVideo, state.entry);
    update('動画の終了を待っています');
  }

  function endMovie() {
    if (!state || state.pending || state.endedAt || state.path !== location.pathname
        || route(state.path)?.kind !== 'movie') return;
    state.endedAt = Date.now();
    save();
  }

  let ui;
  function tick() {
    const now = Date.now();
    const current = route(location.pathname);
    if (current && !ui?.isConnected && document.body) ui = mount();
    if (!current && ui?.isConnected) ui.remove();
    if (routeSeen !== location.pathname) {
      routeSeen = location.pathname;
      routeSince = now;
      activeVideo = null;
    }
    if (!state) {
      clearMarker();
      if (current) update();
      return;
    }
    if (!current || current.chapter !== state.chapter) return stop('対象の章から移動したため停止しました');
    if (state.pending && now > state.pending.until) return stop('次の教材への遷移を確認できませんでした');
    if (state.path !== location.pathname && (!state.pending || state.pending.kind !== current.kind
        || (state.pending.material && state.pending.material !== current.material)
        || (state.pending.id && state.pending.id !== current.id))) return stop('ページが切り替わったため停止しました');
    if (now - routeSince < 850) return;
    const row = selection(current.kind);
    if (!row) return update(current.kind === 'report' ? 'レポートリストの表示を待っています'
      : '必修教材リストの表示を待っています');
    if (state.pending) {
      if (state.path === location.pathname || describe(row).title !== state.pending.title
          || (state.pending.index !== undefined && rowIndex(row) !== state.pending.index)) return;
      state.path = location.pathname;
      state.entry = newId();
      state.previousFrameSource = state.pending.previousFrameSource;
      state.pending = null;
      state.request = null;
      state.endedAt = 0;
      state.readyAt = 0;
      save();
    }
    if (current.kind === 'movie') movie(row, now);
    else if (current.kind === 'report') report(current, row, now);
    else quiz(current, row, now);
  }

  setInterval(tick, 450);
  tick();
})();
