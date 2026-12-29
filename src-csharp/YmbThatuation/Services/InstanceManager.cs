using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using YmbThatuation.Ipc;
using YmbThatuation.Models;

namespace YmbThatuation.Services;

/// <summary>
/// 各サービスのWebView2(ProfileNameでプロファイル分離)の生成・破棄・表示切替を管理する。
/// Tauri版のactivate/select_instance/sleep_service/hide_others相当。
/// </summary>
public class InstanceManager
{
    private const string SettingsKey = "__settings";

    /// <summary>
    /// 音声の再生状態を監視し、変化時にwindow.chrome.webview.postMessageでホストへ通知する。
    /// 再生中のサービスを、自動スリープとメモリ抑圧(MemoryUsageTargetLevel.Low)の対象外にするために使う。
    /// 見ているもの:
    /// - DOM上のaudio/video要素
    /// - DOMに挿入されない new Audio().play()(通知音など。document まで play イベントが届かない)
    /// - WebRTCの接続中(SlackのHuddle、Meet、Teams等の通話。音声要素が無い/見つからないことがある)
    /// </summary>
    private const string MediaPlaybackScript = @"(function(){
  if (window.__ymbMediaScanStarted) return;
  window.__ymbMediaScanStarted = true;
  var last = null;
  var frameId = Math.random().toString(36).slice(2);
  var detached = new Set();
  var peers = new Set();
  function isPlayingEl(el) { return !el.paused && !el.ended && el.currentTime > 0; }
  function isAnyPlaying() {
    var els = document.querySelectorAll('audio, video');
    for (var i = 0; i < els.length; i++) {
      if (isPlayingEl(els[i])) return true;
    }
    var found = false;
    detached.forEach(function (el) {
      if (isPlayingEl(el)) found = true;
      else if (el.ended || el.paused) detached.delete(el);
    });
    if (found) return true;
    peers.forEach(function (pc) {
      if (pc.connectionState === 'closed') peers.delete(pc);
      else if (pc.connectionState === 'connected') found = true;
    });
    return found;
  }
  function report() {
    var playing = isAnyPlaying();
    // 再生中は、数秒おきに「まだ再生中」と知らせる(ホスト側が、知らせの途絶えたフレームを終わったものとして扱う)
    if (playing === last && !playing) return;
    last = playing;
    try { window.chrome.webview.postMessage({ type: 'media', playing: playing, frame: frameId }); } catch (e) {}
  }
  try {
    var origPlay = HTMLMediaElement.prototype.play;
    HTMLMediaElement.prototype.play = function () {
      try { detached.add(this); this.addEventListener('ended', report); this.addEventListener('pause', report); } catch (e) {}
      var result = origPlay.apply(this, arguments);
      setTimeout(report, 0);
      return result;
    };
  } catch (e) {}
  ['RTCPeerConnection', 'webkitRTCPeerConnection'].forEach(function (name) {
    var Orig = window[name];
    if (!Orig) return;
    var Wrapped = function () {
      var pc = Reflect.construct(Orig, arguments, new.target || Wrapped);
      peers.add(pc);
      pc.addEventListener('connectionstatechange', report);
      return pc;
    };
    Wrapped.prototype = Orig.prototype;
    Object.setPrototypeOf(Wrapped, Orig);
    window[name] = Wrapped;
  });
  document.addEventListener('play', report, true);
  document.addEventListener('pause', report, true);
  document.addEventListener('ended', report, true);
  setInterval(report, 5000);
  window.addEventListener('pagehide', function () {
    try { window.chrome.webview.postMessage({ type: 'media', playing: false, frame: frameId }); } catch (e) {}
  });
  report();
})();";

    /// <summary>
    /// Ctrl+1〜9でサービスを切り替えるショートカット。サービスページ内にフォーカスが
    /// あっても効くようにするため、各サービスのページにも注入する(無効時の判定は
    /// SelectByIndexAsync側で行うため、ここでは常に注入してpostMessageするだけ)。
    /// </summary>
    private const string ShortcutScript = @"(function(){
  if (window.__ymbShortcutScanStarted) return;
  window.__ymbShortcutScanStarted = true;
  document.addEventListener('keydown', function(e){
    if (!e.ctrlKey || e.altKey || e.metaKey) return;
    var n = parseInt(e.key, 10);
    if (n >= 1 && n <= 9) {
      try { window.chrome.webview.postMessage({ type: 'shortcut', digit: n }); } catch (_) {}
    }
  }, true);
})();";

    /// <summary>
    /// 隠れた状態で読み込まれ、まだ一度も音を出していないページでは、Chromium が音の読み込みを
    /// 表示されるまで保留する(Slack が隠れたまま自分で読み込み直すと、ハドルの着信音が、表示するまで鳴らない)。
    /// 読み込みが終わるたびに、消音のごく短い無音(0.1秒)を1回鳴らして「音を出したことのあるページ」にしておく。
    /// data: が CSP で禁止されている場合に備えて blob: でも試し、結果を診断ログ(prime-ok / prime-paused / prime-retry / prime-ng)に残す。
    /// 効果は実測で確かめたもので、Chromium の内部の動きに頼っている。WebView2 Runtime の更新で効かなくなる可能性があるため、ログは当面残す。
    /// ネットワークからの読み込みは保留の対象になるため、data: / blob: を使う。
    /// </summary>
    private const string MediaPrimeScript = @"(function(){
  if (window.__ymbMediaPrimed) return;
  window.__ymbMediaPrimed = true;
  var B64 = 'UklGRkQDAABXQVZFZm10IBAAAAABAAEAQB8AAEAfAAABAAgAZGF0YSADAACAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgICAgA==';
  function post(ev, d) {
    try { window.chrome.webview.postMessage({ type: 'diag', ev: ev, d: d || {}, vis: document.visibilityState, focus: document.hasFocus(), frame: 'top' }); } catch (e) {}
  }
  function tryPlay(src, via, next) {
    var done = function () { if (via === 'blob') { try { URL.revokeObjectURL(src); } catch (e) {} } };
    try {
      var a = new Audio(src);
      a.muted = true;
      // 念のため、再生が終わるまで参照を持っておく
      window.__ymbPrimeAudio = a;
      var p = a.play();
      if (p && p.then) {
        p.then(function () { done(); post('prime-ok', { via: via }); },
          function (e) {
            done();
            // 隠れたページの消音の再生は、省電力のため止められる(AbortError)。
            // この場合も、隠れたまま鳴らす音が保留されなくなることを、実測で確かめた。
            if (e && e.name === 'AbortError') { post('prime-paused', { via: via }); return; }
            if (next) { post('prime-retry', { via: via, name: e && e.name }); next(); } else post('prime-ng', { via: via, name: e && e.name });
          });
      }
    } catch (e) {
      done();
      if (next) next(); else post('prime-ng', { via: via, name: e && e.name });
    }
  }
  tryPlay('data:audio/wav;base64,' + B64, 'data', function () {
    try {
      var bin = atob(B64), u = new Uint8Array(bin.length);
      for (var i = 0; i < bin.length; i++) u[i] = bin.charCodeAt(i);
      tryPlay(URL.createObjectURL(new Blob([u], { type: 'audio/wav' })), 'blob', null);
    } catch (e) { post('prime-ng', { via: 'blob', name: e && e.name }); }
  });
})();";

    /// <summary>
    /// 着信音が鳴らない問題の原因を調べるための診断用スクリプト(Slack のページだけに働く)。
    /// 音の再生要求、表示・フォーカスの変化、WebSocket の接続状態(ハドル関連のメッセージの種類だけ)を、
    /// window.chrome.webview.postMessage でホストへ送る。メッセージの本文は送らない。
    /// </summary>
    private const string DiagnosticScript = @"(function(){
  try {
    if (!/(^|\.)slack\.com$/.test(location.hostname)) return;
    if (window.__ymbDiagStarted) return;
    window.__ymbDiagStarted = true;
    var frame = (window === window.top) ? 'top' : 'sub';
    var count = 0;
    function post(ev, d) {
      try { window.chrome.webview.postMessage({ type: 'diag', ev: ev, d: d || {}, vis: document.visibilityState, focus: document.hasFocus(), frame: frame }); } catch (e) {}
    }
    function clip(s, n) { s = String(s == null ? '' : s); return s.length > n ? s.slice(0, n) : s; }
    post('start', { url: clip(location.origin + location.pathname, 80) });
    document.addEventListener('visibilitychange', function () { post('visibility'); });
    window.addEventListener('focus', function () { post('focus'); });
    window.addEventListener('blur', function () { post('blur'); });
    try {
      var origPlay = HTMLMediaElement.prototype.play;
      HTMLMediaElement.prototype.play = function () {
        var src = clip((this.currentSrc || this.src || '').split('?')[0], 100);
        post('play', { src: src, muted: this.muted, vol: this.volume });
        var r = origPlay.apply(this, arguments);
        try { if (r && r.then) r.then(function () { post('play-ok', { src: src }); }, function (e) { post('play-rejected', { src: src, name: e && e.name }); }); } catch (e) {}
        return r;
      };
    } catch (e) {}
    ['AudioBufferSourceNode', 'OscillatorNode'].forEach(function (n) {
      try {
        var P = window[n] && window[n].prototype;
        if (!P || !P.start) return;
        var o = P.start;
        P.start = function () { post('webaudio-start', { node: n, ctx: this.context && this.context.state }); return o.apply(this, arguments); };
      } catch (e) {}
    });
    try {
      var WS = window.WebSocket;
      var WSW = function (url, protocols) {
        var ws = protocols === undefined ? new WS(url) : new WS(url, protocols);
        var host = '';
        try { host = new URL(url).host; } catch (e) {}
        host = clip(host, 60);
        post('ws-new', { host: host });
        ws.addEventListener('open', function () { post('ws-open', { host: host }); });
        ws.addEventListener('close', function (e) { post('ws-close', { host: host, code: e.code, clean: e.wasClean }); });
        ws.addEventListener('error', function () { post('ws-error', { host: host }); });
        ws.addEventListener('message', function (e) {
          count++;
          try {
            var raw = e.data;
            if (typeof raw !== 'string' || raw.length > 200000) return;
            if (raw.indexOf('huddle') < 0 && raw.indexOf('sh_room') < 0) return;
            var m = JSON.parse(raw);
            post('ws-msg', { t: clip(m && m.type, 60), sub: clip(m && m.subtype, 40) });
          } catch (x) {}
        });
        return ws;
      };
      WSW.prototype = WS.prototype;
      ['CONNECTING', 'OPEN', 'CLOSING', 'CLOSED'].forEach(function (k) { WSW[k] = WS[k]; });
      window.WebSocket = WSW;
    } catch (e) {}
    if (frame === 'top') {
      setInterval(function () { post('ws-stat', { msgs: count }); count = 0; }, 60000);
    }
  } catch (e) {}
})();";

    /// <summary>診断ログ用。Slack の再生状態が変わったときだけ記録するための、直前の値。</summary>
    private bool _lastSlackPlaying;

    private readonly Grid _contentHost;
    private readonly FrameworkElement _welcomePanel;
    private readonly WebView2 _sidebarWebView;
    private readonly CoreWebView2Environment _environment;
    private readonly ConfigStore _configStore;
    private readonly string _wwwrootDir;
    private readonly string _virtualHost;
    private readonly Dictionary<string, WebView2> _webviews = new();
    private readonly Dictionary<string, Grid> _containers = new();
    private readonly Dictionary<string, System.Windows.Controls.TextBox> _urlBars = new();
    private readonly Dictionary<string, RowDefinition> _urlBarRows = new();
    private readonly Dictionary<string, uint> _unread = new();
    private readonly UnreadNotificationTracker _notifyTracker = new();
    private readonly NoticeBatcher _batcher = new();
    // 通知を出したあと、クリックや表示をページへ知らせるために、Web 通知の元オブジェクトを覚えておく。
    private readonly Dictionary<WebNotice, CoreWebView2Notification> _webSources = new();
    private System.Windows.Threading.DispatcherTimer? _noticeTimer;
    private readonly Dictionary<string, DateTime> _hiddenSince = new();
    private readonly MediaPlaybackTracker _mediaPlaying = new();
    private WebView2? _settingsWebView;
    private System.Threading.Timer? _backgroundTimer;
    private int _backgroundTick;

    public string? ActiveId { get; private set; }

    /// <summary>ブラウザプロセスが落ちた時に表示していたサービス。再起動後に同じ画面へ戻すために使う。</summary>
    public string? ActiveIdBeforeCrash { get; private set; }
    public string? PendingWakeId { get; private set; }
    public IpcBridge? Bridge { get; set; }
    public TrayService? Tray { get; set; }
    public MemoryService? Memory { get; set; }
    public ExtensionsService? Extensions { get; set; }
    public UpdateCheckService? UpdateCheck { get; set; }

    /// <summary>本体の新バージョンが見つかっていれば、その確認結果。サイドバーの更新ボタンの表示に使う。</summary>
    public UpdateCheckResult? AppUpdate { get; set; }
    public PopupManager? Popup { get; set; }

    public InstanceManager(Grid contentHost, FrameworkElement welcomePanel, WebView2 sidebarWebView, CoreWebView2Environment environment, ConfigStore configStore, string wwwrootDir, string virtualHost)
    {
        _contentHost = contentHost;
        _welcomePanel = welcomePanel;
        _sidebarWebView = sidebarWebView;
        _environment = environment;
        _configStore = configStore;
        _wwwrootDir = wwwrootDir;
        _virtualHost = virtualHost;
    }

    public bool IsAlive(string id) => _webviews.ContainsKey(id);

    public Dictionary<string, uint> GetBrowserProcessIds()
    {
        var result = new Dictionary<string, uint>();
        foreach (var (id, webview) in _webviews)
        {
            try
            {
                if (webview.CoreWebView2 != null)
                {
                    result[id] = (uint)webview.CoreWebView2.BrowserProcessId;
                }
            }
            catch (InvalidOperationException)
            {
                // ブラウザプロセスがクラッシュ後、CoreWebView2が無効になっている場合はスキップ。
            }
        }
        return result;
    }

    public List<UiInstance> GetUiState()
    {
        var config = _configStore.Get();
        var result = new List<UiInstance>();
        foreach (var inst in config.Instances)
        {
            var alive = IsAlive(inst.Id);
            result.Add(new UiInstance
            {
                Id = inst.Id,
                Name = inst.Name,
                Color = inst.Color,
                Letter = Recipes.Letter(inst),
                Recipe = inst.Recipe,
                CustomIcon = inst.CustomIcon,
                Alive = alive,
                Active = alive ? ActiveId == inst.Id : PendingWakeId == inst.Id,
                Unread = _unread.GetValueOrDefault(inst.Id, 0u),
            });
        }
        return result;
    }

    public async Task ActivateAsync(string id)
    {
        if (PendingWakeId == id) PendingWakeId = null;

        if (!_webviews.TryGetValue(id, out var webview))
        {
            var config = _configStore.Get();
            var inst = config.Instances.FirstOrDefault(i => i.Id == id)
                ?? throw new InvalidOperationException($"インスタンスが見つかりません: {id}");

            var container = new Grid();
            var urlBarRow = new RowDefinition
            {
                Height = config.Settings.UrlBarEnabled ? GridLength.Auto : new GridLength(0),
            };
            container.RowDefinitions.Add(urlBarRow);
            container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            var homeUrl = Recipes.ResolveUrl(inst);

            webview = new WebView2();
            Grid.SetRow(webview, 1);
            var urlBarUi = BuildUrlBar(id, homeUrl, out var urlBar, out var reloadBtn);
            container.Children.Add(urlBarUi);
            container.Children.Add(webview);
            _contentHost.Children.Add(container);
            _containers[id] = container;
            _urlBars[id] = urlBar;
            _urlBarRows[id] = urlBarRow;

            try
            {
                var options = _environment.CreateCoreWebView2ControllerOptions();
                options.ProfileName = id;
                await webview.EnsureCoreWebView2Async(_environment, options);
                webview.CoreWebView2.Profile.DefaultDownloadFolderPath = PathUtil.GetDownloadsFolder();

                var useChromeUa = inst.ChromeUa ?? Recipes.DefaultChromeUa(inst.Recipe);
                if (useChromeUa)
                {
                    webview.CoreWebView2.Settings.UserAgent = Recipes.ChromeUserAgent;
                }

                await webview.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(UnreadParser.InjectedScript);
                webview.CoreWebView2.DocumentTitleChanged += (_, _) =>
                    OnTitleChanged(id, webview.CoreWebView2.DocumentTitle);

                await webview.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(MediaPlaybackScript);
                await webview.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(ShortcutScript);
                await webview.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(DiagnosticScript);
                webview.CoreWebView2.WebMessageReceived += (_, e) => OnWebMessageReceived(id, e);

                webview.CoreWebView2.ContextMenuRequested += (_, e) => OnContextMenuRequested(e);
                webview.CoreWebView2.ProcessFailed += (_, e) => OnProcessFailed(id, e);
                webview.CoreWebView2.NewWindowRequested += (_, e) => OnNewWindowRequested(id, e);
                // Basic 認証(ユーザー名とパスワード)の要求に、入力窓で答える
                BasicAuth.Attach(webview.CoreWebView2,
                    () => System.Windows.Application.Current?.MainWindow,
                    () => ThemePalette.Get(_configStore.Get().Settings.Theme));
                webview.CoreWebView2.PermissionRequested += (_, e) => OnPermissionRequested(e);
                webview.CoreWebView2.NotificationReceived += (_, e) => OnNotificationReceived(id, e);
                webview.CoreWebView2.DownloadStarting += (_, e) => OnDownloadStarting(e);
                webview.CoreWebView2.SourceChanged += (_, _) => urlBar.Text = webview.Source.ToString();
                webview.CoreWebView2.NavigationStarting += (_, _) =>
                {
                    reloadBtn.Content = "✕";
                    if (reloadBtn.Tag is string[] labels) reloadBtn.ToolTip = labels[1];
                };
                webview.CoreWebView2.NavigationCompleted += (_, navArgs) =>
                {
                    if (navArgs.IsSuccess) _ = PrimeMediaAsync(webview);
                    reloadBtn.Content = "⟳";
                    if (reloadBtn.Tag is string[] labels) reloadBtn.ToolTip = labels[0];
                };
            }
            catch
            {
                // WebView2生成の途中(EnsureCoreWebView2Async等)で失敗した場合、
                // _webviews[id]は未登録のままだが_containers[id]等は登録済みのため、
                // 呼び出し元の再試行時に古いcontainer/webviewがvisual treeとメモリに
                // 残留してしまう(orphan leak)。ここで確実に後始末してから再スローする。
                _containers.Remove(id);
                _urlBars.Remove(id);
                _urlBarRows.Remove(id);
                _contentHost.Children.Remove(container);
                webview.Dispose();
                throw;
            }

            await LoadExtensionsIntoAsync(webview, inst);

            webview.Source = new Uri(homeUrl);
            urlBar.Text = webview.Source.ToString();
            _webviews[id] = webview;

            if (inst.ForceRenavigate)
            {
                ScheduleForceRenavigate(id, webview, homeUrl);
            }
        }

        HideOthers(id);
        ActiveId = id;
        _containers[id].Visibility = Visibility.Visible;
    }

    /// <summary>
    /// 初回ナビゲーションがabout:blankのまま固まって画面が真っ白になることがある
    /// (YouTube Music等)サービス向けの再ナビゲートキック。設定で有効化されている
    /// 場合のみ、2秒待って明示的に再度Navigateし直す(Tauri版のforce_renavigate相当)。
    /// このサービスが既にスリープ/削除/別サービスに切り替わっていた場合は何もしない。
    /// </summary>
    private void ScheduleForceRenavigate(string id, WebView2 webview, string homeUrl)
    {
        _ = Task.Delay(2000).ContinueWith(_ =>
        {
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                if (!_webviews.TryGetValue(id, out var current) || current != webview) return;
                try
                {
                    webview.CoreWebView2.Navigate(homeUrl);
                }
                catch
                {
                    // ブラウザプロセスが既に無効化されている等は無視(他の復旧経路に任せる)。
                }
            });
        });
    }

    /// <summary>
    /// URLバー(戻る/進む/ホーム/再読込(読込中は中止)/外部ブラウザ+アドレス欄)のUIを構築する。
    /// 設定でOFFの場合は行の高さを0にして非表示にする(ActivateAsync/ApplyUrlBarVisibility参照)。
    /// ボタンの配色は現在のテーマ(ThemePalette)に合わせる。
    /// </summary>
    private Grid BuildUrlBar(string id, string homeUrl, out System.Windows.Controls.TextBox urlBar, out System.Windows.Controls.Button reloadBtn)
    {
        var config = _configStore.Get();
        var theme = ThemePalette.Get(config.Settings.Theme);
        var t = Translations.Load(_wwwrootDir, config.Settings.Language);
        var barBg = ToBrush(theme.Bar);
        var btnBg = ToBrush(theme.Button);
        var btnHoverBg = ToBrush(theme.ButtonHover);
        var fg = ToBrush(theme.Text);
        var borderBrush = ToBrush(theme.Border);

        var bar = new Grid { Background = barBg, Height = 30 };
        for (var i = 0; i < 5; i++)
        {
            bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var backBtn = new System.Windows.Controls.Button { Content = "◀", ToolTip = t.GetValueOrDefault("urlbar.back", "戻る") };
        var fwdBtn = new System.Windows.Controls.Button { Content = "▶", ToolTip = t.GetValueOrDefault("urlbar.forward", "進む") };
        var homeBtn = new System.Windows.Controls.Button { Content = "⌂", ToolTip = t.GetValueOrDefault("urlbar.home", "ホーム") };
        var reloadButton = new System.Windows.Controls.Button { Content = "⟳" };
        var externalBtn = new System.Windows.Controls.Button { Content = "↗", ToolTip = t.GetValueOrDefault("urlbar.open_external", "外部ブラウザで開く") };

        var reloadLabel = t.GetValueOrDefault("urlbar.reload", "再読み込み");
        var stopLabel = t.GetValueOrDefault("urlbar.stop", "読み込みを中止");
        reloadButton.ToolTip = reloadLabel;
        reloadButton.Tag = new[] { reloadLabel, stopLabel };
        var textBox = new System.Windows.Controls.TextBox
        {
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 0, 8, 0),
            Margin = new Thickness(4, 4, 4, 4),
            Background = btnBg,
            Foreground = fg,
            BorderBrush = borderBrush,
            BorderThickness = new Thickness(1),
            CaretBrush = fg,
        };

        var col = 0;
        foreach (var btn in new[] { backBtn, fwdBtn, homeBtn, reloadButton, externalBtn })
        {
            StyleFlatButton(btn, btnBg, btnHoverBg, fg);
            Grid.SetColumn(btn, col++);
            bar.Children.Add(btn);
        }
        Grid.SetColumn(textBox, col);
        bar.Children.Add(textBox);

        backBtn.Click += (_, _) =>
        {
            if (_webviews.TryGetValue(id, out var wv) && wv.CoreWebView2.CanGoBack) wv.CoreWebView2.GoBack();
        };
        fwdBtn.Click += (_, _) =>
        {
            if (_webviews.TryGetValue(id, out var wv) && wv.CoreWebView2.CanGoForward) wv.CoreWebView2.GoForward();
        };
        homeBtn.Click += (_, _) =>
        {
            if (_webviews.TryGetValue(id, out var wv)) wv.CoreWebView2.Navigate(homeUrl);
        };
        reloadButton.Click += (_, _) =>
        {
            if (!_webviews.TryGetValue(id, out var wv)) return;
            if ((string)reloadButton.Content == "✕") wv.CoreWebView2.Stop();
            else wv.CoreWebView2.Reload();
        };
        externalBtn.Click += (_, _) =>
        {
            if (_webviews.TryGetValue(id, out var wv)) OpenInExternalBrowser(wv.Source?.ToString());
        };
        textBox.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            if (!_webviews.TryGetValue(id, out var wv)) return;
            var text = textBox.Text.Trim();
            if (string.IsNullOrEmpty(text)) return;
            if (!text.Contains("://")) text = "https://" + text;
            if (Uri.TryCreate(text, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                wv.CoreWebView2.Navigate(uri.ToString());
            }
        };

        urlBar = textBox;
        reloadBtn = reloadButton;
        return bar;
    }

    /// <summary>Buttonの既定の立体的なWin32風枠を、テーマ配色のフラットな角丸ボタンに置き換える。</summary>
    private static void StyleFlatButton(System.Windows.Controls.Button btn, System.Windows.Media.Brush bg, System.Windows.Media.Brush hoverBg, System.Windows.Media.Brush fg)
    {
        btn.Background = bg;
        btn.Foreground = fg;
        btn.BorderThickness = new Thickness(0);
        btn.Cursor = System.Windows.Input.Cursors.Hand;
        btn.FontSize = 13;
        btn.Width = 32;
        btn.Template = FlatButtonTemplate;
        btn.MouseEnter += (_, _) => btn.Background = hoverBg;
        btn.MouseLeave += (_, _) => btn.Background = bg;
    }

    private static ControlTemplate? _flatButtonTemplate;

    internal static ControlTemplate FlatButtonTemplate => _flatButtonTemplate ??= (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
        @"<ControlTemplate xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" TargetType=""Button"">
            <Border Background=""{TemplateBinding Background}"" CornerRadius=""4"" Margin=""2"">
              <ContentPresenter HorizontalAlignment=""Center"" VerticalAlignment=""Center"" TextElement.Foreground=""{TemplateBinding Foreground}""/>
            </Border>
          </ControlTemplate>");

    private static System.Windows.Media.Brush ToBrush(string hex) =>
        new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));

    /// <summary>設定変更時、生存中の各サービスのURLバー表示/非表示を即時反映する。</summary>
    public void ApplyUrlBarVisibility()
    {
        var enabled = _configStore.Get().Settings.UrlBarEnabled;
        foreach (var row in _urlBarRows.Values)
        {
            row.Height = enabled ? GridLength.Auto : new GridLength(0);
        }
    }

    /// <summary>
    /// アプリ終了時に呼ぶ。生存中の全WebView2(サイドバー/待機画面/設定画面/各サービス)を
    /// 明示的に破棄する。WPFのWindowが閉じてもWebView2のCoreWebView2Controllerは
    /// 自動Disposeされず、msedgewebview2.exeの孤児プロセスが残留することがあるため。
    /// </summary>
    public void DisposeAll()
    {
        _backgroundTimer?.Dispose();
        _backgroundTimer = null;

        Popup?.DisposeAll();

        foreach (var webview in _webviews.Values)
        {
            webview.Dispose();
        }
        _webviews.Clear();
        _containers.Clear();
        _urlBars.Clear();
        _urlBarRows.Clear();

        _settingsWebView?.Dispose();
        _settingsWebView = null;

        // _welcomePanelはネイティブWPF要素(WebView2ではない)のため明示的なDisposeは不要。
        _sidebarWebView.Dispose();
    }

    /// <summary>
    /// 展開済みChrome拡張をWebView2プロファイルに読み込む。Tauri版のload_extensions_into相当。
    /// 有効にしていない拡張がプロファイルに残っていると、使わないサービスでも拡張の常駐処理(Service Worker)と
    /// 全ページへの注入が動き続けてメモリを食うため、有効なもの以外は外す。
    /// </summary>
    private async Task LoadExtensionsIntoAsync(WebView2 webview, InstanceCfg inst)
    {
        if (Extensions == null) return;
        var profile = webview.CoreWebView2.Profile;
        var wantedIds = new HashSet<string>(StringComparer.Ordinal);
        var addFailed = false;

        if (inst.EnabledExtensions.Count > 0)
        {
            foreach (var ext in Extensions.ScanExtensions())
            {
                if (!inst.EnabledExtensions.Contains(System.IO.Path.GetFileName(ext.Path))) continue;
                try
                {
                    var added = await profile.AddBrowserExtensionAsync(ext.Path);
                    wantedIds.Add(added.Id);
                }
                catch (Exception e)
                {
                    addFailed = true;
                    System.Diagnostics.Debug.WriteLine($"[ext] failed {ext.Path}: {e.Message}");
                }
            }
        }

        // 追加に失敗したものがあると、有効にしたいものまで外してしまう恐れがあるので、その回は外さない。
        if (addFailed) return;

        try
        {
            foreach (var registered in await profile.GetBrowserExtensionsAsync())
            {
                if (wantedIds.Contains(registered.Id)) continue;
                try
                {
                    await registered.RemoveAsync();
                    System.Diagnostics.Debug.WriteLine($"[ext] removed {registered.Id} ({registered.Name}) from instance {inst.Id}");
                }
                catch (Exception e)
                {
                    System.Diagnostics.Debug.WriteLine($"[ext] remove failed {registered.Id}: {e.Message}");
                }
            }
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine($"[ext] list failed for instance {inst.Id}: {e.Message}");
        }
    }

    public async Task SelectInstanceAsync(string id)
    {
        if (IsAlive(id))
        {
            await ActivateAsync(id);
            return;
        }

        // そのサービスの「すぐ解除する」設定がオンなら、待機画面を出さずに、そのまま起こして表示する。
        if (_configStore.Get().Instances.FirstOrDefault(i => i.Id == id)?.WakeOnClick == true)
        {
            await ActivateAsync(id);
            return;
        }

        HideOthers(null);
        PendingWakeId = id;
        _welcomePanel.Visibility = Visibility.Visible;
    }

    public Task SleepAsync(string id)
    {
        if (_webviews.Remove(id, out var webview))
        {
            if (_containers.Remove(id, out var container))
            {
                _contentHost.Children.Remove(container);
            }
            _urlBars.Remove(id);
            _urlBarRows.Remove(id);
            webview.Dispose();
        }
        ClearUnread(id);
        _mediaPlaying.Remove(id);
        if (PendingWakeId == id) PendingWakeId = null;
        if (ActiveId == id)
        {
            ActiveId = null;
            _welcomePanel.Visibility = Visibility.Visible;
        }
        return Task.CompletedTask;
    }

    public Task ReloadAsync(string id)
    {
        if (_webviews.TryGetValue(id, out var webview))
        {
            webview.CoreWebView2.Reload();
        }
        return Task.CompletedTask;
    }

    public Task RemoveInstanceAsync(string id)
    {
        if (_webviews.Remove(id, out var webview))
        {
            if (_containers.Remove(id, out var container))
            {
                _contentHost.Children.Remove(container);
            }
            _urlBars.Remove(id);
            _urlBarRows.Remove(id);
            webview.Dispose();
        }
        ClearUnread(id);
        _mediaPlaying.Remove(id);
        if (PendingWakeId == id) PendingWakeId = null;
        if (ActiveId == id) ActiveId = null;
        return Task.CompletedTask;
    }

    private void ClearUnread(string id)
    {
        _notifyTracker.Remove(id);
        _batcher.Remove(id);
        if (_unread.Remove(id))
        {
            Tray?.UpdateOverlayBadge(_unread.Values.Sum(v => (int)v));
        }
    }

    /// <summary>MediaPlaybackScriptからのpostMessageを受け、再生中状態を記録する。</summary>
    private void OnWebMessageReceived(string id, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            var json = JsonSerializer.Deserialize<JsonElement>(e.WebMessageAsJson);
            if (!json.TryGetProperty("type", out var typeEl)) return;
            switch (typeEl.GetString())
            {
                case "media":
                    if (json.TryGetProperty("playing", out var playingEl))
                    {
                        var frame = json.TryGetProperty("frame", out var frameEl) ? frameEl.GetString() ?? "" : "";
                        _mediaPlaying.Update(id, frame, playingEl.GetBoolean(), DateTime.UtcNow);
                        if (IsSlack(id) && playingEl.GetBoolean() != _lastSlackPlaying)
                        {
                            _lastSlackPlaying = playingEl.GetBoolean();
                            DiagnosticLog.Default.Write("media", $"{id} playing={_lastSlackPlaying}");
                        }
                        // 非表示のまま再生が開始/停止された場合も、メモリ抑圧の適用状態を
                        // 更新する(再生中はLowにしないため、バックグラウンドでも途切れない)。
                        if (_webviews.TryGetValue(id, out var mediaWebview)
                            && _containers.TryGetValue(id, out var mediaContainer))
                        {
                            ApplyMemoryTargetLevel(id, mediaWebview,
                                mediaContainer.Visibility == Visibility.Visible);
                        }
                    }
                    break;
                case "diag":
                    // 無音の再生(prime-*)は全サービスで起きるため、Slack の記録が押し出されないよう Slack だけ残す
                    if (GetString(json, "ev").StartsWith("prime-", StringComparison.Ordinal) && !IsSlack(id)) break;
                    DiagnosticLog.Default.Write("page",
                        $"{id} {GetString(json, "frame")} {GetString(json, "ev")} vis={GetString(json, "vis")} " +
                        $"focus={(json.TryGetProperty("focus", out var focusEl) ? focusEl.ToString() : "")} " +
                        DiagnosticLog.Clip(json.TryGetProperty("d", out var dEl) ? dEl.GetRawText() : "", 300));
                    break;
                case "shortcut":
                    if (json.TryGetProperty("digit", out var digitEl))
                    {
                        _ = SelectByIndexAsync(digitEl.GetInt32());
                    }
                    break;
            }
        }
        catch (JsonException)
        {
            // 不正な形式のメッセージは無視。
        }
    }

    /// <summary>
    /// Ctrl+1〜9ショートカット用。設定で無効化されていれば何もしない。
    /// 1始まりのインデックスでconfig.Instancesの該当サービスを選択/起動する。
    /// </summary>
    public Task SelectByIndexAsync(int oneBasedIndex)
    {
        var config = _configStore.Get();
        if (!config.Settings.KeyboardShortcutsEnabled) return Task.CompletedTask;

        var inst = config.Instances.ElementAtOrDefault(oneBasedIndex - 1);
        return inst == null ? Task.CompletedTask : SelectInstanceAsync(inst.Id);
    }

    private void OnTitleChanged(string id, string title)
    {
        var count = UnreadParser.Parse(title);
        var prev = _unread.GetValueOrDefault(id, 0u);
        if (count == prev) return;

        _unread[id] = count;
        Tray?.UpdateOverlayBadge(_unread.Values.Sum(v => (int)v));

        // 新着として通知するかどうかは、件数の推移だけで決める(UnreadNotificationTracker)。
        if (!_notifyTracker.OnCountChanged(id, count)) return;

        var config = _configStore.Get();
        var inst = config.Instances.FirstOrDefault(i => i.Id == id);
        if (!config.Settings.Notifications || inst?.NotifyMuted == true) return;

        // 本アプリを前面で見ていて、そのサービスが表示中なら、通知しても邪魔なだけなので出さない。
        if (IsUserViewing(id)) return;

        QueueNotice(new UnreadNotice(id, inst?.Name ?? id, count));
    }

    private static string GetString(JsonElement json, string name) =>
        json.TryGetProperty(name, out var el) ? DiagnosticLog.Clip(el.ToString(), 40) : "";

    /// <summary>診断ログの対象(Slack のサービス)か。</summary>
    private bool IsSlack(string id) =>
        _configStore.Get().Instances.FirstOrDefault(i => i.Id == id)?.Recipe == "slack";

    /// <summary>読み込みが終わったページで、消音の無音を1回鳴らす(MediaPrimeScript を参照)。</summary>
    private static async Task PrimeMediaAsync(WebView2 webview)
    {
        try
        {
            if (webview.CoreWebView2 != null) await webview.CoreWebView2.ExecuteScriptAsync(MediaPrimeScript);
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException)
        {
            // サービスが閉じられた直後などは、何もしない。
        }
    }

    /// <summary>そのサービスが、いまユーザーの目の前に表示されているか。</summary>
    private bool IsUserViewing(string id)
    {
        if (ActiveId != id) return false;
        var window = System.Windows.Application.Current?.MainWindow;
        return window is { IsVisible: true, IsActive: true } && window.WindowState != WindowState.Minimized;
    }

    /// <summary>
    /// 通知を溜める。バルーンは1度に1つしか出せず、続けて出すと前のものが消えてしまうため、
    /// 少しだけ待って、その間に来たものを1つの通知にまとめる。
    /// </summary>
    private void QueueNotice(UnreadNotice notice)
    {
        // 直前に Web 通知(送信者・本文つき)を出したサービスは、件数の通知を重ねて出さない
        if (!_batcher.AddUnread(notice)) return;
        StartNoticeTimer();
    }

    /// <summary>
    /// サービス自身が出した Web 通知(Slack の「◯◯さんからのメッセージ」など)を受け取り、アプリの通知として出す。
    /// 以前は Web 通知を全て拒否して、タイトルの未読件数だけで通知していたため、
    /// 送信者や本文が分からず、タイトルに件数を出さないサービスでは通知自体が出なかった。
    /// 既定の通知(WebView2が出すもの)は出さず、ミュートや通知の設定、表示中の判定は未読件数の通知と同じに揃える。
    /// </summary>
    private void OnNotificationReceived(string id, CoreWebView2NotificationReceivedEventArgs e)
    {
        e.Handled = true;

        var config = _configStore.Get();
        var inst = config.Instances.FirstOrDefault(i => i.Id == id);
        if (inst?.Recipe == "slack")
        {
            DiagnosticLog.Default.Write("notify",
                $"{id} title={DiagnosticLog.Clip(e.Notification.Title, 60)} bodyLen={e.Notification.Body?.Length ?? 0} " +
                $"silent={e.Notification.IsSilent} viewing={IsUserViewing(id)} " +
                $"enabled={config.Settings.Notifications} muted={inst.NotifyMuted}");
        }
        if (!config.Settings.Notifications || inst?.NotifyMuted == true) return;
        if (IsUserViewing(id)) return;

        var n = e.Notification;
        var notice = new WebNotice(id, inst?.Name ?? id, n.Title ?? "", n.Body ?? "", n.IsSilent);
        _webSources[notice] = n;
        _batcher.AddWeb(notice);
        StartNoticeTimer();
    }

    private void StartNoticeTimer()
    {
        if (_noticeTimer == null)
        {
            _noticeTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
            _noticeTimer.Tick += (_, _) =>
            {
                _noticeTimer.Stop();
                FlushNotices();
            };
        }
        if (!_noticeTimer.IsEnabled) _noticeTimer.Start();
    }

    private void FlushNotices()
    {
        var (web, unread) = _batcher.Drain();
        if (web.Count == 0 && unread.Count == 0) return;

        var translations = Translations.LoadOrEmpty(_wwwrootDir, _configStore.Get().Settings.Language);
        var (title, body, primaryId) = NotificationText.BuildBatch(web, unread, translations);

        // クリックしたときにページへ知らせる先(先頭の Web 通知)と、表示したことを知らせる先
        var primary = web.FirstOrDefault(n => n.Id == primaryId);
        var sources = web.Select(n => _webSources.GetValueOrDefault(n)).Where(s => s != null).Cast<CoreWebView2Notification>().ToList();
        var clickSource = primary != null ? _webSources.GetValueOrDefault(primary) : null;
        foreach (var n in web) _webSources.Remove(n);

        // 通知をクリックしたら、ウインドウを前面に出して該当サービスを表示する
        Tray?.ShowNotification(title, body, () =>
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                Tray?.ShowMainWindow();
                _ = ActivateAsync(primaryId);
                SafeReport(() => clickSource?.ReportClicked());
            }));
        foreach (var s in sources) SafeReport(() => s.ReportShown());

        // 消音の指定(IsSilent)の通知だけなら、音は鳴らさない
        var allSilent = unread.Count == 0 && web.All(n => n.Silent);
        if (web.Any(n => IsSlack(n.Id)))
        {
            DiagnosticLog.Default.Write("flush", $"web={web.Count} unread={unread.Count} allSilent={allSilent}");
        }
        if (!allSilent) Tray?.PlayNotificationSound();
    }

    /// <summary>ページへの報告(表示した・クリックされた)。サービスが閉じられていると失敗するので、握りつぶす。</summary>
    private static void SafeReport(Action report)
    {
        try { report(); }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException or ObjectDisposedException) { }
    }

    /// <summary>
    /// ブラウザプロセスクラッシュ(新規ポップアップの鍵マーククリック等)時に、
    /// 無効化されたWebViewを破棄してインスタンスを再生成可能な状態に戻す。
    /// </summary>
    private void OnProcessFailed(string id, CoreWebView2ProcessFailedEventArgs e)
    {
        System.Diagnostics.Debug.WriteLine($"[process-failed] {id}: {e.ProcessFailedKind}");
        DiagnosticLog.Default.Write("process-failed", $"{id} {e.ProcessFailedKind}");

        if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited
            || e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessUnresponsive)
        {
            // ページ単体のクラッシュ/応答なしは、Controller自体は有効なため再読み込みで復旧する。
            if (_webviews.TryGetValue(id, out var renderFailedWebview))
            {
                renderFailedWebview.CoreWebView2.Reload();
            }
            return;
        }

        if (e.ProcessFailedKind != CoreWebView2ProcessFailedKind.BrowserProcessExited) return;

        if (_webviews.Remove(id, out var webview))
        {
            if (_containers.Remove(id, out var container))
            {
                _contentHost.Children.Remove(container);
            }
            _urlBars.Remove(id);
            _urlBarRows.Remove(id);
            webview.Dispose();
        }
        if (ActiveId == id)
        {
            ActiveIdBeforeCrash = id;
            ActiveId = null;
            _welcomePanel.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// target="_blank"や window.open() による新規ウインドウ要求への対応。
    /// 親のサービスと同じプロファイルの別ウインドウ(PopupWindow)で開き、NewWindow に割り当てる。
    /// これにより window.opener / postMessage / window.close() が通常のブラウザと同じように動き、
    /// OAuth の弾窓や、Slackハドルのように window.open() の戻り値を使うページも完了する。
    /// about:blank の空ポップアップ(後から JS で中身を書き込むパターン)も同じ経路で扱う。
    /// ポップアップを作れなかった場合は、URL があれば外部ブラウザで開く。
    /// </summary>
    private void OnNewWindowRequested(string instanceId, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (Popup == null)
        {
            if (PopupWindow.IsOpenableUri(e.Uri))
            {
                e.Handled = true;
                OpenInExternalBrowser(e.Uri);
            }
            return;
        }

        // 非同期で WebView2 を作る間、イベントを完了させないために deferral を取る(同期的に取得する必要がある)。
        var deferral = e.GetDeferral();
        var theme = ThemePalette.Get(_configStore.Get().Settings.Theme);
        var owner = System.Windows.Application.Current?.MainWindow;
        _ = Popup.HandleAsync(e, deferral, _environment, instanceId, theme, owner);
    }

    /// <summary>
    /// 既定のWebView2はダウンロード中/完了のUIを一切出さないため、画面右下に
    /// 進捗表示ウインドウを出す(クリックでフォルダを開く、完了後しばらくして自動で消える)。
    /// </summary>
    private void OnDownloadStarting(CoreWebView2DownloadStartingEventArgs e)
    {
        var op = e.DownloadOperation;
        var fileName = System.IO.Path.GetFileName(op.ResultFilePath);
        var settings = _configStore.Get().Settings;
        var translations = Translations.LoadOrEmpty(_wwwrootDir, settings.Language);
        var win = new DownloadNotificationWindow(fileName, op.ResultFilePath, ThemePalette.Get(settings.Theme), translations);
        win.SetCancelAction(() => op.Cancel());
        win.Show();

        op.BytesReceivedChanged += (_, _) =>
            win.Dispatcher.Invoke(() => win.UpdateProgress(op.BytesReceived, op.TotalBytesToReceive));

        op.StateChanged += (_, _) =>
            win.Dispatcher.Invoke(() =>
            {
                switch (op.State)
                {
                    case CoreWebView2DownloadState.Completed:
                        win.SetCompleted();
                        break;
                    case CoreWebView2DownloadState.Interrupted:
                        win.SetInterrupted();
                        break;
                }
            });
    }

    /// <summary>
    /// カメラ/マイクは既定では権限バーが出るだけで、枠なしウインドウだと見落とされ
    /// Slackハドル等の通話機能が無反応に見える原因になるため自動許可する。
    /// Web標準通知は許可して、NotificationReceived でアプリの通知として出す(既定の通知は出さない)。
    /// </summary>
    private void OnPermissionRequested(CoreWebView2PermissionRequestedEventArgs e)
    {
        switch (e.PermissionKind)
        {
            case CoreWebView2PermissionKind.Camera:
            case CoreWebView2PermissionKind.Microphone:
                e.State = CoreWebView2PermissionState.Allow;
                break;
            case CoreWebView2PermissionKind.Notifications:
                e.State = CoreWebView2PermissionState.Allow;
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// ページ側JSが任意文字列を渡せる(window.open/リンクhref)ため、http/https以外
    /// (ローカルパスやUNCパス等)はShellExecuteで実行されないよう拒否する。
    /// </summary>
    public static void OpenInExternalBrowser(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return;
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed)) return;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return;

        Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
    }

    /// <summary>
    /// サービスページ内のリンク右クリック時、既定の「リンクを新しいウインドウ/タブで開く」を
    /// 「デフォルトブラウザで開く」1項目に置き換える(NewWindowRequestedの挙動と一致させ、
    /// 「開く」系の項目が複数並ぶのを防ぐ)。
    /// </summary>
    private void OnContextMenuRequested(CoreWebView2ContextMenuRequestedEventArgs e)
    {
        var target = e.ContextMenuTarget;
        if (string.IsNullOrEmpty(target.LinkUri)) return;

        for (var i = e.MenuItems.Count - 1; i >= 0; i--)
        {
            var name = e.MenuItems[i].Name;
            if (name == "openLinkInNewWindow" || name == "openLinkInNewTab")
            {
                e.MenuItems.RemoveAt(i);
            }
        }

        var config = _configStore.Get();
        var t = Translations.Load(_wwwrootDir, config.Settings.Language);
        var label = t.GetValueOrDefault("ctxmenu.open_in_browser", "デフォルトブラウザで開く");

        var item = _environment.CreateContextMenuItem(label, null, CoreWebView2ContextMenuItemKind.Command);
        item.CustomItemSelected += (_, _) => OpenInExternalBrowser(target.LinkUri);
        e.MenuItems.Insert(0, item);
    }

    public async Task ShowContextMenuAsync(string id, bool alive, double x, double y)
    {
        var config = _configStore.Get();
        var t = Translations.Load(_wwwrootDir, config.Settings.Language);

        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = _sidebarWebView,
            Placement = PlacementMode.RelativePoint,
            HorizontalOffset = x,
            VerticalOffset = y,
        };

        if (alive)
        {
            menu.Items.Add(MakeMenuItem(t, "ctxmenu.sleep", () => SleepAsync(id)));
            menu.Items.Add(MakeMenuItem(t, "ctxmenu.reload", () => ReloadAsync(id)));
        }
        else
        {
            menu.Items.Add(MakeMenuItem(t, "ctxmenu.wake_up", () => ActivateAsync(id)));
        }
        menu.Items.Add(MakeMenuItem(t, "ctxmenu.edit", () => OpenSettingsAsync(id)));

        menu.IsOpen = true;
        await Task.CompletedTask;
    }

    private static System.Windows.Controls.MenuItem MakeMenuItem(Dictionary<string, string> t, string key, Func<Task> action)
    {
        var item = new System.Windows.Controls.MenuItem { Header = t.GetValueOrDefault(key, key) };
        item.Click += async (_, _) => await action();
        return item;
    }

    public async Task OpenSettingsAsync(string? editId)
    {
        if (_settingsWebView == null)
        {
            _settingsWebView = new WebView2();
            _contentHost.Children.Add(_settingsWebView);

            var options = _environment.CreateCoreWebView2ControllerOptions();
            options.ProfileName = "settings";
            await _settingsWebView.EnsureCoreWebView2Async(_environment, options);
            _settingsWebView.CoreWebView2.SetVirtualHostNameToFolderMapping(
                _virtualHost, _wwwrootDir, CoreWebView2HostResourceAccessKind.Allow);
            if (Bridge != null)
            {
                _settingsWebView.CoreWebView2.AddHostObjectToScript("ymb", Bridge);
            }

            var page = editId != null ? $"settings.html?edit={Uri.EscapeDataString(editId)}" : "settings.html";
            _settingsWebView.Source = new Uri($"https://{_virtualHost}/{page}");
        }
        else if (editId != null)
        {
            await _settingsWebView.CoreWebView2.ExecuteScriptAsync(
                $"window.startEditById && window.startEditById({JsonSerializer.Serialize(editId)})");
        }

        HideOthers(SettingsKey);
        _settingsWebView.Visibility = Visibility.Visible;
    }
    private void HideOthers(string? keep)
    {
        DiagnosticLog.Default.Write("view", $"show={keep ?? "none"}");
        foreach (var (otherId, container) in _containers)
        {
            var visible = otherId == keep;
            if (visible)
            {
                container.Visibility = Visibility.Visible;
                _hiddenSince.Remove(otherId);
            }
            else
            {
                container.Visibility = Visibility.Collapsed;
                _hiddenSince.TryAdd(otherId, DateTime.UtcNow);
            }
            if (_webviews.TryGetValue(otherId, out var webview))
            {
                ApplyMemoryTargetLevel(otherId, webview, visible);
            }
        }

        _welcomePanel.Visibility = keep == null ? Visibility.Visible : Visibility.Collapsed;
        if (_settingsWebView != null)
        {
            var settingsVisible = keep == SettingsKey;
            _settingsWebView.Visibility = settingsVisible ? Visibility.Visible : Visibility.Collapsed;
            if (_settingsWebView.CoreWebView2 != null)
            {
                _settingsWebView.CoreWebView2.MemoryUsageTargetLevel = settingsVisible
                    ? CoreWebView2MemoryUsageTargetLevel.Normal
                    : CoreWebView2MemoryUsageTargetLevel.Low;
            }
        }
    }

    /// <summary>
    /// 表示中または音声/動画再生中のWebViewはNormal、それ以外(バックグラウンド)の
    /// WebViewはLowにして、WebView2のインスタンスごとのメモリ消費を抑える。
    /// Lowでもページ状態は維持されるため、表示へ戻した際に一瞬で復帰する。
    /// </summary>
    private void ApplyMemoryTargetLevel(string id, WebView2 webview, bool visible)
    {
        if (webview.CoreWebView2 == null) return;
        try
        {
            // ポップアップ(Slack Huddle等)が開いている間は、親ページが非表示でも抑圧しない。
            var playing = _mediaPlaying.IsPlaying(id, DateTime.UtcNow) || Popup?.HasOpenFor(id) == true;
            webview.CoreWebView2.MemoryUsageTargetLevel = visible || playing
                ? CoreWebView2MemoryUsageTargetLevel.Normal
                : CoreWebView2MemoryUsageTargetLevel.Low;
        }
        catch (InvalidOperationException)
        {
            // CoreWebView2が無効化された直後等は無視。
        }
    }

    /// <summary>
    /// 10秒ごとにメモリ使用量を集計し、60秒ごとに自動スリープ判定を行う。
    /// Tauri版のspawn_background相当。
    /// </summary>
    public void StartBackgroundTimer()
    {
        _backgroundTimer = new System.Threading.Timer(_ => OnBackgroundTick(), null,
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    }

    private void OnBackgroundTick()
    {
        Dictionary<string, uint>? browserProcessIds = null;
        System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            browserProcessIds = GetBrowserProcessIds());
        Memory?.Refresh(browserProcessIds ?? new());

        if (++_backgroundTick % 6 != 0) return;

        var settings = _configStore.Get().Settings;
        if (settings.SleepAfterMinutes == 0) return;

        var keepAwakeIds = _configStore.Get().Instances
            .Where(i => i.KeepAwake)
            .Select(i => i.Id)
            .ToHashSet();

        var limit = TimeSpan.FromMinutes(settings.SleepAfterMinutes);
        var now = DateTime.UtcNow;
        var expired = _hiddenSince
            .Where(kv => !keepAwakeIds.Contains(kv.Key) && !_mediaPlaying.IsPlaying(kv.Key, now)
                && now - kv.Value >= limit)
            .Select(kv => kv.Key)
            .ToList();

        foreach (var id in expired)
        {
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                // Huddle等のポップアップが開いている間にスリープすると、親ごとポップアップも閉じてしまう。
                if (Popup?.HasOpenFor(id) == true) return;
                System.Diagnostics.Debug.WriteLine($"[auto-sleep] {id}");
                DiagnosticLog.Default.Write("auto-sleep", id);
                _ = SleepAsync(id);
                _hiddenSince.Remove(id);
            });
        }
    }
}
