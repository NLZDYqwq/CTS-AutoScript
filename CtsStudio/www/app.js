/* ============================================================================
   CTS AutoScript — 前端逻辑
   ----------------------------------------------------------------------------
   职责：
     1. 与 WebView2 宿主通信（收/发 JSON 消息）；
     2. 无宿主时自动回退到 mock.js 的假数据，进入「预览模式」；
     3. 渲染各页面：概览 / 道具 / 计时器 / 自动点击 / 日志 / 设置。

   通信协议（与 C# 宿主约定，勿随意更改）：
     前端 → 宿主：window.chrome.webview.postMessage(JSON.stringify({type:...}))
     宿主 → 前端：window.chrome.webview.addEventListener('message', ...)
                  e.data 可能是对象，也可能是 JSON 字符串，本文件已做兼容。
   ========================================================================== */

(function () {
  'use strict';

  /* ========================================================================
     一、基础设施：宿主桥 / 状态 / 工具函数
     ====================================================================== */

  var host = (function () {
    // WebView2 宿主对象；直接用浏览器打开时为 undefined
    return (typeof window.chrome !== 'undefined' && window.chrome.webview)
      ? window.chrome.webview
      : null;
  })();

  var IS_PREVIEW = !host;   // 预览模式标记

  /** 全局状态（单一数据源，渲染函数只读它） */
  var state = {
    view: 'agent',
    connected: false,

    // 软件信息（宿主 appInfo 消息覆盖；没有宿主时用这里的默认值）
    appInfo: {
      name: 'CTS AutoScript',
      version: '1.0.0',
      subtitle: 'Cell to Singularity 自动化工具箱'
    },

    // 前置组件状态（宿主 prereqStatus 消息覆盖）
    prereq: {
      gameDir: '', bepinex: false, plugin: false,
      webview2: false, agentVersion: '', message: ''
    },

    // 最近一次更新检查结果（宿主 updateResult 消息覆盖）
    update: null,

    // 存档（单存档模型：同一时刻只载入一份）
    saveDir: '',
    save: null,                        // { path, size, mtime, sha1, counts, bank, items, timers, custom }

    // 道具表格
    items: [],
    itemQuery: '',
    itemGroup: 'all',
    itemOnlyOwned: false,
    sortKey: 'id',
    sortDir: 'asc',
    page: 1,
    pageSize: 50,

    // 代理
    agent: {
      connected: false, running: false, rate: 10, respectLimit: true,
      tapCount: 0, verifiedTaps: 0, notReadySkips: 0, limitSkips: 0,
      failCount: 0, lastError: '', lastRate: 0,
      // 旧版代理还会下发 tapTargets（多选目标），前端已改为只读展示、不再消费该字段
      tapTargets: 'evo',
   // 用户手选的货币（空 = 全部适用）；点击货币条目的选中态来自它
   tapTargetsSelected: '',
   // 是否自动点进度条节点（活动里蜜蜂那种）
   tapProgressBar: true,
      // 当前仿真类型：main / dino / beyond / event / invalid / ''（未知）
      simType: '',
      // 因所选目标全部不适用当前仿真而跳过的次数
      simSkips: 0,
      bankALog10: '',
      // 各货币量级，形如 "evo:1.61e168,idea:2.57e152"（banks 缺失时的兜底数据源）
      bankLog10: '',
      // 宿主下发的货币显示名，形如 "evo=熵,idea=想法,sci=突变,dino=化石"（活动场景是活动自己的币名）
      currencyNames: '',
      // 当前模拟适用的货币 key，逗号分隔，如 "evo,idea"；空串表示没有下发
      currencyApplicable: '',
      // 当前模拟的货币数量（活动场景来自游戏数据，1..4）
      currencyCount: 0,
      // 货币存量，形如 "熵 1.61e168;想法 2.57e152"（宿主已按当前模拟过滤好，前端只按 ; 拆）
      banks: ''
    },

    // 计时器
    timers: [],

    // 日志
    logs: [],
    logAutoScroll: true,
    logLevel: 'normal',      // normal = 只看普通日志 | detail = 连详细日志一起看

    // 函数总览页：哪些函数固定到侧栏「函数」下的子标签（默认 7 项全固定）
    pinnedFns: {
      autoTap: true, autoReward: true, autoNanobot: true,
      autoBuyUpgrade: true, autoBuyGarden: true, autoReboot: true,
      autoPredict: true, autoEventPush: true
    },

    // 设置
    // 默认 light：Claude 风格本身就是暖白浅色，跟随系统在深色 Windows 上会变黑底，
    // 与设计语言相冲。用户仍可在设置里切「跟随系统 / 深色」。
    settings: { theme: 'light', detectGame: true, autoLoad: true }
  };

  /** 仿真类型 → 中文名（与代理侧 DescribeSim 一致） */
  var SIM_LABEL = {
    main: '主进化', dino: '恐龙', beyond: '超越', event: '事件', invalid: '未知'
  };

  /**
   * 解析宿主下发的货币名串 "evo=熵,idea=想法" → {evo:'熵', idea:'想法'}。
   * 按第一个 = 拆，名字里可能有英文/中文/空格，只去两端空白；缺名字的段直接丢弃。
   */
  function parseCurrencyNames(raw) {
    var out = {};
    var parts = String(raw === undefined || raw === null ? '' : raw).split(',');
    for (var i = 0; i < parts.length; i++) {
      var seg = parts[i];
      var eq = seg.indexOf('=');
      if (eq <= 0) continue;
      var key = seg.slice(0, eq).trim().toLowerCase();
      var name = seg.slice(eq + 1).trim();
      if (key && name) out[key] = name;
    }
    return out;
  }

  /**
   * 把宿主下发的逗号分隔 key 串拆成数组（去重、保序）。
   * 这里**不做白名单校验**：活动场景的货币种数由游戏数据决定，不一定还是那四种。
   */
  function parseKeyList(raw) {
    var parts = String(raw === undefined || raw === null ? '' : raw).toLowerCase().split(/[,;|\s]+/);
    var out = [];
    for (var i = 0; i < parts.length; i++) {
      var p = parts[i].trim();
      if (p && out.indexOf(p) < 0) out.push(p);
    }
    return out;
  }

  /**
   * 解析宿主回报的各货币量级串 "evo:1.61e168,idea:2.57e152" → {evo:'1.61e168', ...}
   * （banks 字段缺失时的兜底数据源，同样不限定 key 名）
   */
  function parseKeyValueMap(raw) {
    var out = {};
    var s = String(raw === undefined || raw === null ? '' : raw);
    if (!s) return out;
    s.split(',').forEach(function (pair) {
      var i = pair.indexOf(':');
      if (i <= 0) return;
      var k = pair.slice(0, i).trim().toLowerCase();
      var v = pair.slice(i + 1).trim();
      if (k && v) out[k] = v;
    });
    return out;
  }

  /** 简写：querySelector */
  function $(sel, root) { return (root || document).querySelector(sel); }
  /** 简写：querySelectorAll → 真数组 */
  function $$(sel, root) { return Array.prototype.slice.call((root || document).querySelectorAll(sel)); }

  /* ------------------------------------------------------- 悬浮提示浮层
     为什么不用原生 title：WebView2 里那是一个系统级的黑底 tooltip，
     跟整套暖白 + 珊瑚色的界面完全不是一路。这里改成同风格的浮层，
     文案写在 data-tip 上，鼠标停留一小会儿才出现，扫过不会闪。 */
  function initTooltips() {
    var layer = document.createElement('div');
    layer.className = 'tip-layer';
    layer.hidden = true;
    document.body.appendChild(layer);

    var timer = null;
    var current = null;

    function place(el) {
      var text = el.getAttribute('data-tip') || '';
      if (!text) return;
      current = el;
      layer.textContent = text;
      layer.hidden = false;
      layer.style.visibility = 'hidden';
      var r = el.getBoundingClientRect();
      var w = layer.offsetWidth;
      var h = layer.offsetHeight;
      var x = Math.min(Math.max(8, r.left + r.width / 2 - w / 2), window.innerWidth - w - 8);
      var y = r.top - h - 8;
      if (y < 8) y = r.bottom + 8;              // 顶部放不下就翻到下面
      layer.style.left = Math.round(x) + 'px';
      layer.style.top = Math.round(y) + 'px';
      layer.style.visibility = '';
    }

    function hide() { current = null; layer.hidden = true; }
    function closestTip(node) {
      return (node && node.closest) ? node.closest('[data-tip]') : null;
    }

    document.addEventListener('mouseover', function (e) {
      var el = closestTip(e.target);
      if (!el || el === current) return;
      clearTimeout(timer);
      timer = setTimeout(function () { place(el); }, 260);
    });
    document.addEventListener('mouseout', function (e) {
      if (!closestTip(e.target)) return;
      clearTimeout(timer);
      hide();
    });
    document.addEventListener('mousedown', function () { clearTimeout(timer); hide(); }, true);
    window.addEventListener('blur', function () { clearTimeout(timer); hide(); });
    window.addEventListener('resize', function () { clearTimeout(timer); hide(); });
  }

  /* ------------------------------------------------------ 与宿主通信 */

  /** 发送消息给宿主（预览模式下只打日志） */
  function send(payload) {    var json = JSON.stringify(payload);
    if (host) {
      try {
        host.postMessage(json);
      } catch (err) {
        log('ERROR', '发送消息到宿主失败：' + err.message);
      }
    } else {
      // 预览模式没有宿主：把信道内容记为详细日志，普通档不打扰
      log('INFO', '（预览）发往宿主的消息：' + json, null, true);
    }
  }

  /* ---------------------------------------------------- 自检探针（UI 坐标上报）
     ------------------------------------------------------------------------
     为什么需要它：WebView2 的 DOM 不暴露给 Windows UI Automation，
     外部脚本无法「按元素名」找到界面里的按钮，只能靠硬编码像素坐标点击。
     而窗口一旦被拖动或缩放，硬编码坐标就全错了。

     做法：前端把当前所有可交互元素的矩形（CSS 像素）连同伴随的视口信息
     一并发给宿主；宿主用自己的窗口位置 + DPI 缩放换算成「屏幕物理像素」，
     写成 JSON 文件。测试脚本只读该文件、按 key 查坐标，因此与窗口大小、
     位置、DPI 全部解耦。

     自动触发时机：启动、切换视图、窗口 resize、显式请求。
     新增 UI 元素无需改这里——选择器按标签/属性扫描，自动覆盖。
     ====================================================================== */

  /** 参与探针的元素（覆盖所有可点击/可输入的控件，含以后新增的） */
  var PROBE_SELECTOR = [
    'button', 'input', 'select', 'textarea',
    '.nav-item[data-view]', '.nav-sub-item[data-view]', '[data-rate]', '[data-sort]',
    '[data-theme-value]', '[role="radio"]',
    '.chip', '.segment', '.switch-row',
    // 只读「读数」元素：不可点击但测试要断言其数值（如统计卡片 #mTapCount）。
    // 显式标注 [data-probe]，避免把整页文本都扫进来。
    '[data-probe]', '[data-sim]'
  ].join(',');

  /** 需要排除的容器（它们也带 data-view，但整页容器不是可点元素） */
  function probeExcluded(el) {
    // 视图容器 <section class="view" data-view="…"> 本身不算交互元素
    if (el.classList.contains('view')) return true;
    return false;
  }

  /** 给元素生成一个稳定、可读、可查询的 key */
  function probeKey(el, index) {
    if (el.id) return '#' + el.id;

    var attrs = ['data-view', 'data-rate', 'data-sort', 'data-theme-value',
                 'data-mode', 'data-amount'];
    for (var i = 0; i < attrs.length; i++) {
      var v = el.getAttribute(attrs[i]);
      if (v) return '[' + attrs[i] + '="' + v + '"]';
    }

    // 退化为「标签 + 可见文本」，同类多个时带序号
    var text = (el.textContent || '').trim().replace(/\s+/g, ' ').slice(0, 20);
    var seed = el.tagName.toLowerCase() + (text ? ':' + text : '');
    return seed + '#' + index;
  }

  /** 元素是否可见（display:none / 尺寸为 0 的都不上报，避免点到隐藏控件） */
  function isVisible(el, rect) {
    if (rect.width <= 0 || rect.height <= 0) return false;
    var cs = window.getComputedStyle(el);
    if (cs.display === 'none' || cs.visibility === 'hidden') return false;
    if (parseFloat(cs.opacity) < 0.05) return false;
    return true;
  }

  /** 元素是否处于「选中/激活」态（测试据此断言，无需读内部 state） */
  function probeChecked(el) {
    if (el.tagName === 'INPUT') {
      if (el.type === 'checkbox' || el.type === 'radio') return !!el.checked;
      if (el.type === 'range') return el.value;
      return el.value === undefined ? '' : String(el.value);
    }
    // 按钮类：aria-checked / aria-pressed / .is-active / .active / .selected / aria-selected
    if (el.getAttribute('aria-checked') === 'true') return true;
    if (el.getAttribute('aria-pressed') === 'true') return true;
    if (el.getAttribute('aria-selected') === 'true') return true;
    if (el.classList.contains('active') || el.classList.contains('is-active') ||
        el.classList.contains('selected') || el.classList.contains('is-selected')) return true;
    if (el.getAttribute('aria-current') && el.getAttribute('aria-current') !== 'false') return true;
    return false;
  }

  /** 采集当前所有可见可交互元素的矩形 */
  function collectProbe(reason) {
    var items = [];
    var all = document.querySelectorAll(PROBE_SELECTOR);

    for (var i = 0; i < all.length; i++) {
      var el = all[i];
      if (probeExcluded(el)) continue;
      var r = el.getBoundingClientRect();
      if (!isVisible(el, r)) continue;

      // 只保留「当前视图内」的元素：切到别的页时旧页是 display:none，已被上面的可见性过滤掉
      items.push({
        key: probeKey(el, i),
        tag: el.tagName.toLowerCase(),
        text: (el.textContent || '').trim().replace(/\s+/g, ' ').slice(0, 40),
        disabled: !!el.disabled,
        checked: probeChecked(el),
        // 是否被滚动容器裁掉：小窗口下元素可能落在可视区之外，
        // 测试脚本必须先把滚动到可见，否则点击会落到错误位置。
        offscreen: (r.bottom > window.innerHeight + 1) || (r.top < -1),
        rect: {
          x: Math.round(r.left * 100) / 100,
          y: Math.round(r.top * 100) / 100,
          w: Math.round(r.width * 100) / 100,
          h: Math.round(r.height * 100) / 100
        }
      });
    }

    return {
      type: 'probeResult',
      reason: reason || 'manual',
      time: nowTime(),
      view: state.view,
      viewport: {
        width: window.innerWidth,
        height: window.innerHeight,
        dpr: window.devicePixelRatio || 1
      },
      elements: items
    };
  }

  /** 立刻上报一次探针结果 */
  function reportProbe(reason) {
    if (!host) return;   // 预览模式没有宿主可换算屏幕坐标
    send(collectProbe(reason));
  }

  var _probeTimer = null;

  /** 延迟上报（resize 时高频触发，做去抖） */
  function scheduleProbe(reason) {
    if (!host) return;
    if (_probeTimer) clearTimeout(_probeTimer);
    _probeTimer = setTimeout(function () {
      _probeTimer = null;
      reportProbe(reason);
    }, 180);
  }

  /**
   * 把指定 key 的元素滚动到可视区，然后再上报探针。
   * 为什么需要：小窗口下页面内容高于视口，靠下的元素（如点击目标 chip）
   * 在未滚动时坐标落在视口外，测试脚本照着点会点到别处或点空。
   * 测试在点击前调用它，等价于「用户先滚动再点」，是真实交互路径。
   */
  function scrollProbeIntoView(key) {
    var all = document.querySelectorAll(PROBE_SELECTOR);
    for (var i = 0; i < all.length; i++) {
      var el = all[i];
      if (probeExcluded(el)) continue;
      if (probeKey(el, i) !== key) continue;
      try {
        el.scrollIntoView({ block: 'center', inline: 'center', behavior: 'instant' });
      } catch (err) {
        el.scrollIntoView(false);   // 老引擎不支持 options 的兜底
      }
      return true;
    }
    return false;
  }

  /** 兼容处理宿主回调：e.data 可能是对象或 JSON 字符串 */
  function normalizeHostData(data) {
    if (data === null || data === undefined) return null;
    if (typeof data === 'string') {
      var s = data.trim();
      if (!s) return null;
      try {
        return JSON.parse(s);
      } catch (err) {
        // 不是 JSON，就当成一条纯文本日志
        return { type: 'log', level: 'INFO', message: s, time: nowTime() };
      }
    }
    if (typeof data === 'object') return data;
    return { type: 'log', level: 'INFO', message: String(data), time: nowTime() };
  }

  function onHostMessage(e) {
    var msg = normalizeHostData(e && e.data);
    if (msg) handleHostMessage(msg);
  }

  /** 宿主消息分发 */
  function handleHostMessage(msg) {
    switch (msg.type) {
      case 'agentStatus':  applyAgentStatus(msg); break;
      case 'agentData':    applyGardenData(msg.payload); break;
      case 'saveLoaded':   applySaveLoaded(msg); break;
      case 'saveDir':      applySaveDir(msg); break;
      case 'log':          log(msg.level || 'INFO', msg.message || '', msg.time, !!msg.detail); break;
      case 'appInfo':      applyAppInfo(msg); break;
      case 'prereqStatus': applyPrereqStatus(msg); break;
      case 'pluginState':  if (window.applyPluginState) window.applyPluginState(msg); break;
      case 'prereqProgress': applyPrereqProgress(msg); break;
      case 'updateResult': applyUpdateResult(msg); break;
      case 'error':        log('ERROR', msg.message || '宿主返回未知错误'); toast(msg.message || '发生错误', 'error'); break;
      case 'probeRequest': reportProbe(msg.reason || 'host'); break;
      case 'probeScroll':
        // 测试脚本要求先把某元素滚进可视区再重算坐标（小窗口必需）
        if (scrollProbeIntoView(msg.key)) {
          // 两帧后再上报，等滚动动画/布局落定
          requestAnimationFrame(function () {
            requestAnimationFrame(function () { reportProbe('scroll:' + msg.key); });
          });
        } else {
          reportProbe('scroll-miss:' + msg.key);
        }
        break;
      default:
        log('WARN', '收到未知类型的宿主消息：' + msg.type);
    }
  }

  /* ---------------------------------------------------------- 小工具 */

  function nowTime() {
    var d = new Date();
    return pad2(d.getHours()) + ':' + pad2(d.getMinutes()) + ':' + pad2(d.getSeconds());
  }

  function pad2(n) { return n < 10 ? '0' + n : '' + n; }

  /** HTML 转义，所有来自存档的字符串都要经过它再拼进 innerHTML */
  function esc(s) {
    if (s === null || s === undefined) return '';
    return String(s)
      .replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;').replace(/'/g, '&#39;');
  }

  /**
   * 把任意「大数」转成数字，用于排序与比较。
   * 输入可能是：number（含极大值）、字符串 "9.63e43"、字符串 "123456"、null。
   * 返回 { m: 尾数, e: 指数 } —— 用科学计数法拆开比较，避免精度丢失导致排序错乱。
   */
  function parseBig(v) {
    if (v === null || v === undefined || v === '') return null;

    if (typeof v === 'number') {
      if (!isFinite(v)) return null;
      if (v === 0) return { m: 0, e: 0 };
      var exp = Math.floor(Math.log10(Math.abs(v)));
      return { m: v / Math.pow(10, exp), e: exp };
    }

    var s = String(v).trim();
    if (!s) return null;

    // 科学计数：1.23e45 / 1.23E+45
    var sci = /^([+-]?\d+(?:\.\d+)?)[eE]([+-]?\d+)$/.exec(s);
    if (sci) {
      var m = parseFloat(sci[1]);
      var e = parseInt(sci[2], 10);
      if (!isFinite(m) || !isFinite(e)) return null;
      if (m === 0) return { m: 0, e: 0 };
      return { m: m, e: e };
    }

    // 纯数字字符串（可能超出 Number 安全范围）
    if (/^[+-]?\d+(\.\d+)?$/.test(s)) {
      var n = parseFloat(s);
      if (!isFinite(n)) return null;
      if (n === 0) return { m: 0, e: 0 };
      var ex = Math.floor(Math.log10(Math.abs(n)));
      return { m: n / Math.pow(10, ex), e: ex };
    }

    return null;
  }

  /** 比较两个大数：a > b 返回正数，a < b 返回负数 */
  function compareBig(a, b) {
    var pa = parseBig(a), pb = parseBig(b);
    if (pa === null && pb === null) return String(a).localeCompare(String(b));
    if (pa === null) return -1;
    if (pb === null) return 1;
    if (pa.e !== pb.e) return pa.e - pb.e;
    return pa.m - pb.m;
  }

  /**
   * 数字格式化（容错 number / string / 科学计数 / BigDouble）。
   * 视觉策略：小数字保留最多 2 位小数；大数字用科学计数显示，完整值放到 title 里。
   */
  function formatNumber(v) {
    if (v === null || v === undefined || v === '') return '—';

    if (typeof v === 'number') {
      if (!isFinite(v)) return String(v);
      if (v === 0) return '0';
      var abs = Math.abs(v);
      if (abs < 1e6) {
        // 整数直接显示，小数去掉多余 0
        return Number.isInteger(v) ? String(v) : String(+v.toFixed(2));
      }
      return v.toExponential(2).replace('e+', 'e');
    }

    var s = String(v).trim();
    if (!s) return '—';

    var p = parseBig(s);
    if (!p) return s;                       // 解析不了就原样显示（例如 "true" / "N/A"）
    if (p.m === 0) return '0';

    // 小于 100 万的普通数值：还原成直观写法
    if (p.e < 6) {
      var n = parseFloat(s);
      if (isFinite(n)) return Number.isInteger(n) ? String(n) : String(+n.toFixed(2));
      return s;
    }

    // 大数：统一成 "9.63e43" 形式
    var mant = p.m.toFixed(2).replace(/\.?0+$/, '');
    return mant + 'e' + p.e;
  }

  /** 数字千分位（统计用） */
  function formatInt(v) {
    var n = Number(v);
    if (!isFinite(n)) return String(v);
    return n.toLocaleString('en-US');
  }

  /** 字节数 → 人类可读 */
  function formatBytes(n) {
    n = Number(n);
    if (!isFinite(n) || n <= 0) return '—';
    var units = ['B', 'KB', 'MB', 'GB'];
    var i = 0;
    while (n >= 1024 && i < units.length - 1) { n /= 1024; i++; }
    return (i === 0 ? n : n.toFixed(2)) + ' ' + units[i];
  }

  /** 把可能是 ticks 的超大整数安全转成 BigInt（失败则返回 null） */
  function toBigIntSafe(v) {
    if (v === null || v === undefined || v === '') return null;
    try {
      if (typeof v === 'bigint') return v;
      var s = String(v).trim();
      if (/^[+-]?\d+$/.test(s)) return BigInt(s);
      var n = Number(s);
      if (isFinite(n)) return BigInt(Math.trunc(n));
    } catch (err) { /* 忽略 */ }
    return null;
  }

  /** 吐司提示 */
  function toast(message, kind) {
    var host_ = $('#toastHost');
    if (!host_) return;
    var el = document.createElement('div');
    el.className = 'toast' + (kind ? ' is-' + kind : '');
    el.textContent = message;
    host_.appendChild(el);
    setTimeout(function () {
      el.classList.add('is-out');
      setTimeout(function () { el.remove(); }, 240);
    }, 3200);
  }

  /* ========================================================================
     二、日志
     ====================================================================== */

  var LOG_LIMIT = 2000;   // 日志上限，避免长时间运行后 DOM 无限增长

  function log(level, message, time, detail) {
    level = (level || 'INFO').toUpperCase();
    if (['INFO', 'WARN', 'ERROR'].indexOf(level) < 0) level = 'INFO';
    state.logs.push({
      level: level,
      message: String(message),
      time: time || nowTime(),
      detail: !!detail
    });
    if (state.logs.length > LOG_LIMIT) state.logs.splice(0, state.logs.length - LOG_LIMIT);
    appendLogLine(state.logs[state.logs.length - 1]);
  }

  function appendLogLine(entry) {
    var view = $('#logView');
    if (!view) return;
    var empty = $('.log-empty', view);
    if (empty) empty.remove();

    var line = document.createElement('div');
    line.className = 'log-line log-' + entry.level + (entry.detail ? ' is-detail' : '');
    line.innerHTML =
      '<span class="log-time">' + esc(entry.time) + '</span>' +
      '<span class="log-level">' + esc(entry.level) + '</span>' +
      '<span class="log-msg">' + esc(entry.message) + '</span>';
    view.appendChild(line);

    // 新行按当前档位决定是否显示：普通档下详细日志直接收起
    if (entry.detail && state.logLevel === 'normal') line.style.display = 'none';

    // 控制 DOM 节点数量
    while (view.childElementCount > LOG_LIMIT) view.removeChild(view.firstElementChild);

    updateLogCount();
    if (state.logAutoScroll) view.scrollTop = view.scrollHeight;
  }

  /** 当前档位下应显示的日志条数（普通档不数 is-detail 的行） */
  function visibleLogCount() {
    if (state.logLevel !== 'normal') return state.logs.length;
    var n = 0;
    for (var i = 0; i < state.logs.length; i++) if (!state.logs[i].detail) n++;
    return n;
  }

  function updateLogCount() {
    var el = $('#logCount');
    if (el) el.textContent = formatInt(visibleLogCount()) + ' 条';
  }

  /** 统一按当前档位显示 / 收起详细日志行（样式在 styles.css 的 .log-line.is-detail） */
  function updateLogVisibility() {
    var view = $('#logView');
    if (view) {
      $$('.log-line', view).forEach(function (line) {
        var hide = state.logLevel === 'normal' && line.classList.contains('is-detail');
        line.style.display = hide ? 'none' : '';
      });
      if (state.logAutoScroll) view.scrollTop = view.scrollHeight;
    }
    $$('#logLevelSeg [data-log]').forEach(function (b) {
      var on = b.getAttribute('data-log') === state.logLevel;
      b.classList.toggle('is-active', on);
      b.setAttribute('aria-pressed', on ? 'true' : 'false');
    });
    updateLogCount();
  }

  function setLogLevel(level) {
    state.logLevel = (level === 'detail') ? 'detail' : 'normal';
    updateLogVisibility();
  }

  function clearLogs() {
    state.logs = [];
    var view = $('#logView');
    if (view) view.innerHTML = '<div class="log-empty">暂无日志</div>';
    updateLogCount();
  }

  /* ========================================================================
     三、视图路由
     ====================================================================== */

  var VIEW_META = {
    overview:  { title: '概览',   sub: '存档概览与游戏连接状态' },
    items:     { title: '道具',   sub: '浏览与检索存档中的全部道具条目' },
    timers:    { title: '计时器', sub: '游戏内计时器的剩余时间与进度' },
    functions: { title: '函数',   sub: '全部函数一览，可快速开关、固定到侧栏' },
    agent:     { title: '自动点击', sub: '控制游戏内代理插件' },
    reward:    { title: '自动领奖励', sub: '把没满的加速续满（可选），并领掉离线奖励' },
    nanobot:   { title: '自动机器人', sub: '有机器人就用，冷却期按你选的资源补充' },
    buyupgrade:{ title: '购买 · 进化技术', sub: '按间隔自动买下所有能买的进化与技术' },
    garden:    { title: '购买 · 生命文明', sub: '按逐项配置购买生命与文明' },
    reboot:    { title: '自动重启', sub: '就绪时自动重启模拟，重启后买现实升级' },
    predict:   { title: '预测矩阵', sub: '跟随游戏推荐目标自动研究，满级自动升级' },
    eventpush: { title: '活动推图', sub: '用最短时间买完当前模拟的所有节点，显示预计完成时间（功能尚未完成）' },
    stats:     { title: '统计',   sub: '当前模拟、货币存量与各项累计数据' },
    news:      { title: '更新',   sub: '版本信息、更新内容与功能一览' },
    logs:      { title: '日志',   sub: '运行记录，可切换普通 / 详细两档' },
    debug:     { title: '调试',   sub: '货币数值与插件命令的调试工具' },
    settings:  { title: '设置',   sub: '存档位置、外观、游戏集成与更新源' }
  };

  /** 一级标签 → 它的次级标签列表（「函数」下面挂着自动点击等工具） */
  var VIEW_SUB = {
    functions: ['agent', 'reward', 'nanobot', 'buyupgrade', 'garden', 'reboot', 'predict', 'eventpush']
  };

  /** 该视图是否属于「函数」下的次级标签（进入这些页面都要刷新代理状态） */
  function isFunctionView(name) {
    return VIEW_SUB.functions.indexOf(name) >= 0;
  }

  /** 当前视图属于哪个一级标签（次级视图要把它的一级标签点亮） */
  function parentNavOf(name) {
    var keys = Object.keys(VIEW_SUB);
    for (var i = 0; i < keys.length; i++) {
      if (VIEW_SUB[keys[i]].indexOf(name) >= 0) return keys[i];
    }
    return name;
  }

  /**
   * 一级标签若只作为分组（自己没内容页），落到它的第一个次级标签。
   * 「函数」现在自己也有内容页（函数总览），只有在那个页面不存在或已从界面
   * 摘除（带 hidden）时，才回落到它的第一个次级标签。
   */
  function resolveView(name) {
    var subs = VIEW_SUB[name];
    if (!subs || !subs.length) return name;
    var self = $('.view[data-view="' + name + '"]');
    if (self && !self.hasAttribute('hidden')) return name;
    return subs[0];
  }


  /* ========================================================================
     函数页：六张函数卡
     ------------------------------------------------------------------------
     状态以 agentStatus.functions[] 为准（固定 6 项，顺序不变）；子参数仍读旧
     字段（autoBoost / autoOffline / boostFillUp / nanobotCharges / …）。
     总开关点击时下发 {"command":"setFunction","id":...,"on":...}；子参数一律
     走老命令，因此新前端对尚未升级的代理仍然可用。
     ====================================================================== */

  /** 函数的固定顺序（与代理侧 AgentFunction.Id 一致，顺序不可变；autoEventPush 排在末尾） */
  var FN_IDS = ["autoTap", "autoReward", "autoNanobot", "autoBuyUpgrade", "autoBuyGarden", "autoReboot", "autoEventPush"];

  /** 函数 id → 中文名（吐司文案用） */
  var FN_NAME = {
    autoTap: "自动点击",
    autoReward: "自动领奖励",
    autoNanobot: "自动机器人",
    autoBuyUpgrade: "购买 · 进化技术",
    autoBuyGarden: "购买 · 生命文明",
    autoReboot: "自动重启",
    autoPredict: "预测矩阵",
    autoEventPush: "活动推图",
    rebootReality: "自动购买现实升级"
  };

  /** 各总开关的界面态（functions[] 缺席时按它兜底渲染） */
  var fnOn = {
    rebootReality: false,
    autoTap: false, autoReward: false, autoNanobot: false,
    autoBuyUpgrade: false, autoBuyGarden: false, autoReboot: false,
    autoPredict: false, autoEventPush: false
  };

  /** 机器人补充方式：wait | pass | darwin | auto（与 setNanobotRecharge 的 value 一致） */
  var NANOBOT_RECHARGE = ["wait", "pass", "darwin", "auto"];
  var nanobotRecharge = "auto";

  /** 购买顺序来源：代理下发的 rebootOrderSource → 界面文案 */
  var REBOOT_ORDER_LABEL = {
    "reboot-list": "游戏重购表",
    "priority": "游戏优先表",
    "cost": "价格从低到高",
    "none": "—"
  };

  /** 重启条件：auto = 游戏判定 | time = 按时间 | fills = 按飞升罐（与 setRebootMode 的 value 一致） */
  var REBOOT_MODES = ["auto", "time", "fills"];
  var rebootMode = "auto";

  /** 最近一次 agentStatus 快照，切换视图时用来回填 */
  var lastAgentStatus = null;

  /** 模式字段可能是数字也可能是字符串，统一取整数（缺失当 0） */
  function modeOf(v) {
    var n = parseInt(v, 10);
    return isFinite(n) ? n : 0;
  }

  function setSegment(groupId, value, attr) {
    $$(groupId + " [data-" + attr + "]").forEach(function (b) {
      var on = parseInt(b.getAttribute("data-" + attr), 10) === parseInt(value, 10);
      b.classList.toggle("is-active", on);
      b.setAttribute("aria-pressed", on ? "true" : "false");
    });
  }

  /** 次级标签右侧的「一键启动」按钮 → 函数 id 及它所在的标签 */
  var SUB_TAB = {
    autoTap:        { toggle: "#quickToggle",           nav: "#subAgent" },
    autoReward:     { toggle: "#quickToggleReward",     nav: "#subReward" },
    autoNanobot:    { toggle: "#quickToggleNanobot",    nav: "#subNanobot" },
    autoBuyUpgrade: { toggle: "#quickToggleBuyUpgrade", nav: "#subBuyUpgrade" },
    autoBuyGarden:  { toggle: "#quickToggleGarden",     nav: "#subGarden" },
    autoReboot:     { toggle: "#quickToggleReboot",     nav: "#subReboot" },
    autoPredict:    { toggle: "#quickTogglePredict",    nav: "#subPredict" },
    autoEventPush:  { toggle: "#quickToggleEventPush",  nav: "#subEventPush" }
  };

  /** 一键启动按钮与标签状态点的统一刷新（6 个标签共用一条路径） */
  function setQuickToggle(id, on, connected) {
    var tab = SUB_TAB[id];
    if (!tab) return;
    var btn = $(tab.toggle);
    if (btn) {
      btn.disabled = !connected;
      btn.setAttribute("data-state", on ? "running" : "stopped");
      btn.classList.toggle("is-on", !!on);
      btn.setAttribute("aria-pressed", on ? "true" : "false");
      var tip = !connected ? "未连接游戏，不可用"
        : ((on ? "快速关闭" : "快速开启") + FN_NAME[id]);
      btn.setAttribute("data-tip", tip);
      btn.setAttribute("aria-label", tip);
    }
    var dot = $(tab.nav + " .nav-sub-dot");
    if (dot) {
      dot.classList.toggle("is-running", !!on);
      dot.classList.toggle("is-offline", !connected);
    }
  }

  /** 设置区永远可编辑：总开关关闭只表示「这个函数不生效」，不再锁参数、不再置灰 */
  function setFnBodyEnabled(id) {
    var body = $("#fnBody-" + id);
    if (!body) return;
    body.classList.remove("is-disabled");
    body.setAttribute("aria-disabled", "false");
    $$("input, button, select", body).forEach(function (el) { el.disabled = false; });
  }

  /** functions[] 缺席时的兜底推导（兼容尚未下发该字段的旧代理） */
  function fnOnFromStatus(id, s) {
    switch (id) {
      case "autoTap":
        return !!s.running;
      case "autoReward":
        // ★ 用总开关的权威值，不要拿子模式反推：
        //   以前是 modeOf(autoBoost) > 0 || modeOf(autoOffline) > 0，
        //   结果「自动领奖励」明明关着，只要把「自动加速」改成「仅免费」，
        //   界面就自己变成已开启（真机 bug）。
        return !!s.autoRewardOn;
      case "autoNanobot":
        return (s.nanobotEnabled === undefined || s.nanobotEnabled === null)
          ? modeOf(s.autoNanobot) > 0 : !!s.nanobotEnabled;
      case "autoBuyUpgrade":
        return !!s.autoUpgrade;
      case "autoBuyGarden":
        return !!s.autoGarden;
      case "autoReboot":
        return !!s.autoReboot;
      case "autoPredict":
        return !!s.predict_auto;
      case "autoEventPush":
        return !!s.eventPush;
    }
    return false;
  }

  /** 状态文案：functions[] 没给 state 时本地推导 */
  function fnStateText(id, s, on) {
    switch (id) {
      case "autoTap":
        return s.running ? "运行中 · " + (Number(s.rate) || 0) + " 次/秒" : "已停止";
      case "autoReward": {
        if (!on) return "已停止";
        var parts = [];
        if (modeOf(s.autoBoost) > 0) parts.push("加速");
        if (s.boostFillUp) parts.push("续满");
        if (modeOf(s.autoOffline) > 0) parts.push("离线");
        return parts.length ? "运行中 · " + parts.join(" + ") : "运行中";
      }
      case "autoNanobot":
        return s.nanobotNeedsRecharge ? "等待补充" : "运行中";
      case "autoPredict":
        return on ? "已开启" : "已关闭";
      case "autoEventPush":
        // 刚点过总开关的那一下代理还没回状态，先按本次 on 推导；
        // 代理在 functions[] 里下发的 state 优先级更高，会覆盖这里
        return on ? "已开启" : "已关闭";
      default:
        return on ? "运行中" : "已停止";
    }
  }

  /** 详情文案：functions[] 没给 detail 时本地推导 */
  function fnDetailText(id, s) {
    switch (id) {
      case "autoTap":
        return "已点击 " + formatInt(s.tapCount || 0) + " 次";
      case "autoNanobot":
        return "剩余次数 " + (s.nanobotCharges === undefined || s.nanobotCharges === null
          ? "—" : Number(s.nanobotCharges));
      case "autoBuyGarden":
        return "已买 " + formatInt(s.gardenBought || 0) + " 项";
      case "autoBuyUpgrade":
        return "已买 " + formatInt(s.upgradeBought || 0) + " 项";
      case "autoReboot":
        return "已重启 " + formatInt(s.rebootCount || 0) + " 次";
      case "autoPredict":
        return predictSummary(s);
      case "autoEventPush":
        return "已买 " + formatInt(s.eventPushBought || 0) + " / " + formatInt(s.eventPushTotal || 0);
    }
    return "";
  }

  /** 大按钮上的文字：只放短状态；代理下发的详细状态交给旁边的 #fnState */
  function fnToggleText(on) {
    return on ? "运行中" : "已停止";
  }

  /**
   * 把某个函数的总开关态同步到界面：
   * 橙色大按钮（文字 / data-state / 禁用）、#fnState 文案、参数区置灰、侧栏一键启动按钮。
   * connected 决定大按钮能否点；s 为最近一次 agentStatus；item 为 functions[] 里的那一项。
   */
  function syncFnToggle(id, on, connected, s, item) {
    var cur = s || lastAgentStatus || {};
    var stateText = (item && item.state) ? item.state : fnStateText(id, cur, on);
    // 非主模拟时宿主会把这个函数临时暂停（on=false），但用户的开关设置没变。
    // 按钮上写「已停止」会让人以为是自己关的，所以按宿主给的暂停态单独显示。
    var paused = stateText.indexOf("已暂停") === 0;
    var btnText = paused ? "已暂停" : fnToggleText(on);

    var btn = $("#fnBigToggle-" + id);
    if (btn) {
      btn.disabled = !connected;
      btn.setAttribute("data-state", on ? "running" : "stopped");
      btn.setAttribute("aria-pressed", on ? "true" : "false");
    }
    var label = $("#fnBigToggleLabel-" + id);
    if (label) label.textContent = btnText;
    var st = $("#fnState-" + id);
    if (st) st.textContent = stateText;

    setFnBodyEnabled(id, on);
    setQuickToggle(id, on, connected);
  }

  /** 只在文字真变了才写：状态每秒刷新，重复赋值会让只读行不停重排闪烁 */
  function setTextIfChanged(el, text) {
    if (!el) return;
    if (el.textContent !== text) el.textContent = text;
  }

  /** 把 agentStatus 里与函数页相关的字段刷到界面 */
  function applyAutoStatus(s) {
    lastAgentStatus = s;

    // —— 六个总开关：以 functions[] 为准，缺席时按旧字段推导 ——
    var list = (s.functions && s.functions.length) ? s.functions : [];
    var byId = {};
    list.forEach(function (f) { if (f && f.id) byId[f.id] = f; });

    var connected = !!state.agent.connected;
    FN_IDS.forEach(function (id) {
      var item = byId[id] || null;
      var on = item ? !!item.on : fnOnFromStatus(id, s);
      fnOn[id] = on;
      // 大按钮 + #fnState 文案 + 参数区置灰 + 侧栏一键启动，全由这一条路径同步
      syncFnToggle(id, on, connected, s, item);

      var dt = $("#fnDetail-" + id);
      if (dt) {
        var d = (item && item.detail) ? item.detail : fnDetailText(id, s);
        if (d) {
          // 自动重启：把「条件…」从这行正文里拆出来，放到下面单独一块、字号放大。
          // 只在 id === 'autoReboot' 时生效，其他功能不受影响；整段包 try，出错也不影响界面。
          try {
            if (id === 'autoReboot' && d.indexOf('｜') > 0) {
              var parts = d.split('｜');
              dt.textContent = parts[0];
              var box = document.getElementById('rebootCondBox');
              if (!box) {
                box = document.createElement('div');
                box.id = 'rebootCondBox';
                box.style.cssText = 'margin-top:10px;font-size:14px;line-height:2.1;font-weight:500;letter-spacing:.2px;';
                if (dt.parentNode) dt.parentNode.appendChild(box);
              }
              // 着色：✔ 绿、✘ 红；先转义再加标签，避免把用户文案当 HTML 解析
              var txt = parts.slice(1).join('｜').trim();
              var esc = String(txt).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');
              esc = esc.replace(/✔/g, '<span style="color:var(--ok);font-weight:800">✔</span>')
                       .replace(/✘/g, '<span style="color:var(--bad);font-weight:800">✘</span>');
              esc = esc.replace(/ (开关|飞升|时光|闸门|冷却|时间|罐)/g, '&nbsp;&nbsp;$1');
              box.innerHTML = esc;
            } else {
              dt.textContent = d;
            }
          } catch (e) { dt.textContent = d; }
        }
      }
    });

    // —— 自动领奖励的子参数 ——
    setSegment("#autoBoostSeg", modeOf(s.autoBoost), "mode");
    setSegment("#autoOfflineSeg", modeOf(s.autoOffline), "mode");
    setSwitch("#boostFillToggle", !!s.boostFillUp);
    var bf = $("#boostFillText");
    if (bf) bf.textContent = s.boostFillUp ? "连续续到计时器上限，并自动关弹窗" : "开启后连续续到计时器上限";

    var bs = $("#boostStateText");
    if (bs) {
      var boostLeft = Number(s.boostMinutesLeft) || 0;
      var boostMax = Number(s.boostMaxMinutes) || 0;
      var boostCapped = boostMax > 0 && boostLeft >= boostMax - 1;
      if (s.boostState === "active" && boostCapped) {
        bs.textContent = "已到上限 · " + Math.round(boostLeft) + " / " + Math.round(boostMax) + " 分钟";
      } else if (s.boostState === "active") {
        bs.textContent = "加速中 · 剩余 " + Math.round(boostLeft) + " 分钟";
      } else if (s.boostState === "expired") {
        bs.textContent = s.freeBoostAvailable ? "已过期 · 免费可用" : "已过期 · 免费已用";
      } else {
        bs.textContent = "加速状态未知";
      }
    }

    // —— 自动机器人：补充方式 + 剩余次数 / 冷却剩余 ——
    setNanobotRechargeUI(s.nanobotRecharge);
    // nanobotCharges 可能缺失（旧版代理尚未提供该字段），不能直接拼接 undefined
    var charges = (s.nanobotCharges === undefined || s.nanobotCharges === null)
      ? null : Number(s.nanobotCharges);
    var ns = $("#nanoStateText");
    if (ns) {
      ns.textContent = charges === null
        ? "机器人状态未知"
        : (s.nanobotNeedsRecharge ? "需要补充" : "运行中") + " · 剩 " + charges + " 次";
    }
    var nc = $("#nanoChargesText");
    if (nc) nc.textContent = charges === null ? "—" : charges + " 次";
    var cd = $("#nanoCooldownText");
    if (cd) {
      var cool = (s.nanobotCooldown === undefined || s.nanobotCooldown === null)
        ? null : s.nanobotCooldown;
      cd.textContent = "冷却剩余 " + (cool === null ? "—" : String(cool));
    }

    // —— 自动购买：已买数 / 购买间隔 ——
    var ub = $("#upgradeBoughtText");
    if (ub) ub.textContent = formatInt(s.upgradeBought || 0) + " 项";
    var gb = $("#gardenBoughtText");
    if (gb) gb.textContent = formatInt(s.gardenBought || 0) + " 项";
    setGardenOrderUI(s.gardenOrderMode || (s.gardenAutoOrder ? "cost" : "manual"));
    setSwitch("#gardenPushToggle", !!s.garden_push);
    setSwitch("#gardenSyncToggle", s.garden_sync_auto !== false);
    var gst = $("#gardenSyncText");
    if (gst) gst.textContent = formatGardenSyncText(s);
    var ui = $("#upgradeInterval");
    if (ui && document.activeElement !== ui && s.upgradeInterval !== undefined && s.upgradeInterval !== null) {
      var iv = Number(s.upgradeInterval);
      if (isFinite(iv) && iv > 0) ui.value = String(iv);
    }

    // —— 自动重启：重启进度 / 现实升级币 / 自动买现实升级 / 买序来源 / 已买数 / 重启次数 ——
    var rf = $("#rebootFillText");
    if (rf) {
      rf.textContent = "飞升罐 " + Math.round(s.rebootFills || 0) + " / " + Math.round(s.rebootFillsNeeded || 0);
    }
    var rc = $("#rebootCoinsText");
    if (rc) {
      rc.textContent = "熵比特 " + formatNumber(s.rebootEntrobits) + " · 想法比特 " + formatNumber(s.rebootIdeabits);
    }
    // 自动购买现实升级是自动重启页里的第二张卡：主开关是橙色大按钮，
    // 命令走 setRebootAutoBuy（不进 setFunction 的七项表），状态仍由 rebootAutoBuy 驱动。
    var realityOn = !!s.rebootAutoBuy;
    fnOn.rebootReality = realityOn;
    syncFnToggle("rebootReality", realityOn, connected, s,
      { state: realityOn ? "运行中 · 每 4 秒一轮" : "已关闭" });
    var rdt = $("#fnDetail-rebootReality");
    if (rdt) rdt.textContent = "已买 " + formatInt(s.realityBought || 0) + " 项";

    var ro = $("#rebootOrderText");
    if (ro) {
      var orderSrc = String(s.rebootOrderSource || "none").toLowerCase();
      var orderText = REBOOT_ORDER_LABEL[orderSrc] || "—";
      // auto 模式走过降价兜底时点明，否则用户会疑惑「明明设了推荐优先，怎么买了便宜的」
      if (s.realityFallbackToCost) orderText += "（推荐项买不起，已按价格兜底）";
      ro.textContent = orderText;
    }
    // 购买模式三选一：独立命令 setRealityBuyMode，不进 setFunction 表
    $$("#realityModeRow [data-reality-mode]").forEach(function (c) {
      var m = c.getAttribute("data-reality-mode");
      var on = String(s.realityBuyMode || "auto").toLowerCase() === m;
      c.disabled = !connected;
      c.classList.toggle("is-active", on);
      c.setAttribute("aria-pressed", on ? "true" : "false");
    });
    var rb = $("#rebootBoughtText");
    if (rb) rb.textContent = formatInt(s.realityBought || 0) + " 项";
    var rn = $("#rebootCountText");
    if (rn) rn.textContent = formatInt(s.rebootCount || 0) + " 次";
    // 重启条件（auto / time / fills）+ 各自参数；输入框正在编辑时不回写，避免打断输入
    setRebootModeUI(s.rebootMode);
    var rtm = $("#rebootTimeMinutes");
    if (rtm && document.activeElement !== rtm && s.rebootTimeMinutes !== undefined && s.rebootTimeMinutes !== null) {
      var tmv = Number(s.rebootTimeMinutes);
      if (isFinite(tmv) && tmv > 0) rtm.value = String(Math.round(tmv));
    }
    setRebootTimeLeftUI(s.rebootTimeLeftSeconds);
    var rft = $("#rebootFillsTarget");
    if (rft && document.activeElement !== rft && s.rebootFillsTarget !== undefined && s.rebootFillsTarget !== null) {
      var ftv = Number(s.rebootFillsTarget);
      if (isFinite(ftv) && ftv >= 0) rft.value = String(Math.round(ftv));
    }
    setRebootFillsProgressUI(s.rebootFills, s.rebootFillsTarget, s.rebootFillsNeeded);

    // 设置页里的两个全局项（干跑 / 达尔文护栏）仍由同一份状态驱动
    var dn = $("#darwinNow");
    if (dn) {
      dn.textContent = (s.darwinium === undefined || s.darwinium === null)
        ? "—" : formatInt(s.darwinium);
    }
    setSwitch("#dryRunToggle", !!s.dryRun);

    // —— 活动推图：6 行只读规划结果（数值缺失一律写「—」，不显示 undefined / NaN） ——
    var evBought = predictNum(s.eventPushBought);
    var evTotal = predictNum(s.eventPushTotal);
    setTextIfChanged($("#eventPushProgressText"),
      (evBought === null || evTotal === null || evTotal <= 0)
        ? "—" : "已买 " + formatInt(Math.round(evBought)) + " / " + formatInt(Math.round(evTotal)));
    setTextIfChanged($("#eventPushLockedText"), (predictNum(s.eventPushLocked) || 0) + " 项");
    setTextIfChanged($("#eventPushRemainText"), s.eventPushRemaining ? String(s.eventPushRemaining) : "—");
    setTextIfChanged($("#eventPushEtaText"), s.eventPushEta ? String(s.eventPushEta) : "—");
    setTextIfChanged($("#eventPushSimLeftText"), s.eventPushSimLeft ? String(s.eventPushSimLeft) : "—");
    setTextIfChanged($("#eventPushPlanText"), s.eventPushPlan ? String(s.eventPushPlan) : "—");

    // —— 预测矩阵（Prediction Matrix）：predict_* 一组状态键 ——
    applyPredictStatus(s);

    // —— 函数总览页与统计页：数据与上面同源，一并刷新 ——
    applyFnHomeStatus(s);
    applyStatsStatus(s);
  }

  /** predict_* 数值兜底：缺失 / 空串 / 非数字一律当 null（界面显示「—」，不显示 undefined / NaN） */
  function predictNum(v) {
    if (v === undefined || v === null || v === "") return null;
    var n = Number(v);
    return isFinite(n) ? n : null;
  }

  /** predict_unit 兜底：缺失 / 非字符串 / 全空白都算「没有目标」 */
  function predictUnit(s) {
    var u = (s && typeof s.predict_unit === "string") ? s.predict_unit.trim() : "";
    return u;
  }

  /** 预测矩阵的一句话摘要：「目标 熵增研究 Lv3/10 · 已完成 12 次升级」 */
  function predictSummary(s) {
    s = s || {};
    var unit = predictUnit(s);
    var lv = predictNum(s.predict_level);
    var max = predictNum(s.predict_max);
    var ups = predictNum(s.predict_upgrades);
    return "目标 " + (unit || "—")
      + " Lv" + (lv === null ? "—" : Math.round(lv))
      + "/" + (max === null ? "—" : Math.round(max))
      + " · 已完成 " + (ups === null ? "—" : formatInt(Math.round(ups))) + " 次升级";
  }

  /**
   * 预测矩阵的设置页：读 predict_auto / _linked / _unit / _level / _max /
   * _promote_ready / _progress / _upgrades / _holders / _speed 十个键。
   * 大按钮与侧栏一键启动走 syncFnToggle（与其它函数同一条同步路径），
   * 区别只在点击时下发的命令是 setPredictAuto 而不是 setFunction。
   */
  function applyPredictStatus(s) {
    s = s || {};
    var connected = !!state.agent.connected;

    // functions[] 里若已下发 autoPredict，就以它为准（on / state / detail 都能被代理覆盖）
    var item = null;
    if (s.functions && s.functions.length) {
      for (var i = 0; i < s.functions.length; i++) {
        if (s.functions[i] && s.functions[i].id === "autoPredict") { item = s.functions[i]; break; }
      }
    }
    var on = item ? !!item.on : !!s.predict_auto;
    fnOn.autoPredict = on;
    syncFnToggle("autoPredict", on, connected, s, item);

    var dt = $("#fnDetail-autoPredict");
    if (dt) dt.textContent = (item && item.detail) ? item.detail : predictSummary(s);

    // predict_linked 为假（或旧版代理没发）时提示未接管
    var warn = $("#predictLinkWarn");
    if (warn) warn.hidden = !!s.predict_linked;

    var unit = predictUnit(s);
    var ut = $("#predictUnitText");
    if (ut) ut.textContent = unit || "等待游戏解锁";

    var lv = predictNum(s.predict_level);
    var max = predictNum(s.predict_max);
    var lt = $("#predictLevelText");
    if (lt) {
      lt.textContent = (lv === null && max === null) ? "—"
        : "Lv" + (lv === null ? "—" : Math.round(lv))
          + " / " + (max === null ? "—" : Math.round(max));
    }

    var p = predictNum(s.predict_progress);
    if (p !== null) {
      if (p < 0) p = 0;
      if (p > 1) p = 1;
    }
    var pf = $("#predictProgressFill");
    if (pf) pf.style.width = (p === null ? 0 : p * 100) + "%";
    var ptx = $("#predictProgressText");
    if (ptx) ptx.textContent = p === null ? "—" : Math.round(p * 100) + "%";

    var pr = $("#predictPromoteText");
    if (pr) pr.textContent = s.predict_promote_ready ? "可升级（自动执行）" : "未满级";

    var ups = predictNum(s.predict_upgrades);
    var uTxt = $("#predictUpgradesText");
    if (uTxt) uTxt.textContent = (ups === null ? "—" : formatInt(Math.round(ups))) + " 次";

    var holders = predictNum(s.predict_holders);
    var hTxt = $("#predictHoldersText");
    if (hTxt) hTxt.textContent = (holders === null ? "—" : formatInt(Math.round(holders))) + " 个";

    var sp = predictNum(s.predict_speed);
    var sTxt = $("#predictSpeedText");
    if (sTxt) sTxt.textContent = sp === null ? "—" : "x" + sp.toFixed(2);
  }

  /** 机器人补充方式的 4 段按钮：只切高亮，不改变本地选择 */
  function setNanobotRechargeUI(v) {
    var val = String(v || "").toLowerCase();
    if (NANOBOT_RECHARGE.indexOf(val) < 0) val = nanobotRecharge;
    nanobotRecharge = val;
    $$("#nanobotRechargeSeg [data-recharge]").forEach(function (b) {
      var on = b.getAttribute("data-recharge") === val;
      b.classList.toggle("is-active", on);
      b.setAttribute("aria-pressed", on ? "true" : "false");
    });
  }

  /** 重启条件三选一：切高亮 + 显隐对应的参数行（auto 时两行都藏起来） */
  function setRebootModeUI(mode) {
    var m = String(mode || "").toLowerCase();
    if (REBOOT_MODES.indexOf(m) < 0) m = rebootMode;
    rebootMode = m;
    $$("#rebootModeSeg [data-reboot-mode]").forEach(function (b) {
      var on = b.getAttribute("data-reboot-mode") === m;
      b.classList.toggle("is-active", on);
      b.setAttribute("aria-pressed", on ? "true" : "false");
    });
    var tr = $("#rebootTimeRow");
    if (tr) tr.hidden = m !== "time";
    var fr = $("#rebootFillsRow");
    if (fr) fr.hidden = m !== "fills";
  }

  /** 按时间模式的剩余时间：-1（或 ≤0）= 不适用/已满足，其余按秒拆成分与秒；字段缺失时留占位符 */
  function setRebootTimeLeftUI(sec) {
    var el = $("#rebootTimeLeftText");
    if (!el) return;
    // 旧版代理可能还没有这个字段：不能把「不知道」显示成「已满足」
    if (sec === undefined || sec === null || sec === "") {
      el.textContent = "—";
      return;
    }
    var n = Number(sec);
    if (!isFinite(n)) {
      el.textContent = "—";
      return;
    }
    if (n <= 0) {
      el.textContent = "该模式不需要等待或已满足";
      return;
    }
    var total = Math.round(n);
    el.textContent = "还需 " + Math.floor(total / 60) + " 分 " + (total % 60) + " 秒";
  }

  /** 按飞升罐模式的目标进度：目标为 0（跟随游戏）时用游戏要求数当目标 */
  function setRebootFillsProgressUI(fills, target, needed) {
    var el = $("#rebootFillsProgressText");
    if (!el) return;
    var cur = Math.round(Number(fills) || 0);
    var tgt = Math.round(Number(target) || 0);
    if (tgt <= 0) tgt = Math.round(Number(needed) || 0);
    el.textContent = "当前 " + cur + " / 目标 " + tgt;
  }

  /** 绑定一组模式段按钮（值 1..4，与游戏侧一致） */
  function bindModeGroup(groupId, command) {
    $$(groupId + " [data-mode]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var mode = parseInt(btn.getAttribute("data-mode"), 10);
        setSegment(groupId, mode, "mode");
        send({ type: "agent", command: command, value: String(mode) });
      });
    });
  }

  function initAutoView() {
    // 总开关：橙色大按钮点一次 = 切换该函数，只发一条 setFunction，子参数的联动由代理侧按契约执行。
    // 宿主 MainWindow 的 agent 通道只透传 command 与 value，id/on 会被丢掉，
    // 所以把 id/on 编进 value（代理侧兼容 {"id":...,"on":...} 这种内联 JSON 写法）。
    FN_IDS.forEach(function (id) {
      var btn = $("#fnBigToggle-" + id);
      if (!btn) return;
      btn.addEventListener("click", function () {
        if (btn.disabled) return;
        var on = !fnOn[id];
        fnOn[id] = on;
        syncFnToggle(id, on, true);
        send({ type: "agent", command: "setFunction", value: JSON.stringify({ id: id, on: on }) });
        if (id === "autoTap" && IS_PREVIEW) previewAgentToggle(on);
        toast((on ? "已开启：" : "已关闭：") + FN_NAME[id]);
      });
    });

    bindModeGroup("#autoBoostSeg", "setAutoBoost");
    bindModeGroup("#autoOfflineSeg", "setAutoOffline");

    $$("#nanobotRechargeSeg [data-recharge]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var val = btn.getAttribute("data-recharge");
        if (NANOBOT_RECHARGE.indexOf(val) < 0) return;
        nanobotRecharge = val;
        setNanobotRechargeUI(val);
        send({ type: "agent", command: "setNanobotRecharge", value: val });
      });
    });

    bindSwitch("#boostFillToggle", function (on) {
      var hint = $("#boostFillText");
      if (hint) hint.textContent = on ? "连续续到计时器上限，并自动关弹窗" : "开启后连续续到计时器上限";
      send({ type: "agent", command: "setBoostFillUp", value: on ? "true" : "false" });
    });

    $$("#rebootModeSeg [data-reboot-mode]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var m = btn.getAttribute("data-reboot-mode");
        if (REBOOT_MODES.indexOf(m) < 0) return;
        setRebootModeUI(m);
        send({ type: "agent", command: "setRebootMode", value: m });
      });
    });

    var rtm = $("#rebootTimeMinutes");
    if (rtm) {
      rtm.addEventListener("change", function () {
        var v = Math.round(parseFloat(rtm.value));
        if (!isFinite(v) || v < 1) v = 1;
        if (v > 1440) v = 1440;
        rtm.value = String(v);
        send({ type: "agent", command: "setRebootTime", value: String(v) });
      });
    }

    var rft = $("#rebootFillsTarget");
    if (rft) {
      rft.addEventListener("change", function () {
        var v = Math.round(parseFloat(rft.value));
        if (!isFinite(v) || v < 0) v = 0;
        rft.value = String(v);
        send({ type: "agent", command: "setRebootFillsTarget", value: String(v) });
      });
    }

    bindSwitch("#gardenPushToggle", function (on) {
      send({ type: "agent", command: "setGardenPush", value: on ? "true" : "false" });
    });

    bindSwitch("#gardenSyncToggle", function (on) {
      send({ type: "agent", command: "setGardenSyncAuto", value: on ? "true" : "false" });
    });

    // 立即同步：后端是排队异步执行的，命令发出后立刻读列表只会拿到旧数据，
    // 所以固定等 3 秒再走既有的 loadGardenList()，不复用任何第二套刷新/渲染逻辑。
    bindGardenSyncNow();

    var ui = $("#upgradeInterval");
    if (ui) {
      ui.addEventListener("change", function () {
        var v = parseFloat(ui.value);
        if (!isFinite(v) || v < 0.2) v = 0.2;
        if (v > 60) v = 60;
        ui.value = v;
        send({ type: "agent", command: "setUpgradeInterval", value: v });
      });
    }

    $$("#gardenAmountSeg [data-amount]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var amt = parseInt(btn.getAttribute("data-amount"), 10);
        setSegmentAmount(amt);
        send({ type: "agent", command: "setGardenAmount", value: String(amt) });
      });
    });

    $$("#gardenOrderSeg [data-order]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var mode = btn.getAttribute("data-order");
        setGardenOrderUI(mode);
        send({ type: "agent", command: "setGardenOrderMode", value: mode });
      });
    });

    var iv = $("#gardenInterval");
    if (iv) {
      iv.addEventListener("change", function () {
        var v = parseFloat(iv.value);
        if (!isFinite(v) || v < 0.2) v = 0.2;
        if (v > 60) v = 60;
        iv.value = v;
        send({ type: "agent", command: "setGardenInterval", value: String(v) });
      });
    }

    // 六个次级标签右侧的一键启动按钮。
    // 宿主 MainWindow 的 agent 通道只透传 command 与 value（见上方注释），
    // 所以 id/on 必须序列化进 value 字符串，这是已验证可行的唯一方式。
    FN_IDS.forEach(function (id) {
      var btn = $(SUB_TAB[id].toggle);
      if (!btn) return;
      btn.addEventListener("click", function (e) {
        e.stopPropagation();               // 别冒泡到次级标签（否则顺带切视图）
        if (btn.disabled) return;          // 未连接游戏时不可用
        var on = !fnOn[id];
        fnOn[id] = on;
        syncFnToggle(id, on, true);
        send({ type: "agent", command: "setFunction", value: JSON.stringify({ id: id, on: on }) });
        if (id === "autoTap" && IS_PREVIEW) previewAgentToggle(on);
        toast((on ? "已开启：" : "已关闭：") + FN_NAME[id]);
      });
    });

    // 自动购买现实升级：代理侧是独立命令 setRebootAutoBuy（不进 setFunction 的七项表），
    // 卡片与其它函数页同构，所以大按钮也走 syncFnToggle 这一条刷新路径。
    var realityBtn = $("#fnBigToggle-rebootReality");
    if (realityBtn) {
      realityBtn.addEventListener("click", function () {
        if (realityBtn.disabled) return;
        var on = !fnOn.rebootReality;
        fnOn.rebootReality = on;
        syncFnToggle("rebootReality", on, true, lastAgentStatus,
          { state: on ? "运行中 · 每 4 秒一轮" : "已关闭" });
        send({ type: "agent", command: "setRebootAutoBuy", value: on ? "true" : "false" });
        toast((on ? "已开启：" : "已关闭：") + "自动购买现实升级");
      });
    }

    // 现实升级购买模式（推荐优先 / 只按推荐 / 价格优先）：独立命令，不进 setFunction 表。
    $$("#realityModeRow [data-reality-mode]").forEach(function (c) {
      c.addEventListener("click", function () {
        if (c.disabled) return;
        var mode = c.getAttribute("data-reality-mode");
        if (String(lastAgentStatus && lastAgentStatus.realityBuyMode || "auto").toLowerCase() === mode) return;
        send({ type: "agent", command: "setRealityBuyMode", value: mode });
        if (lastAgentStatus) lastAgentStatus.realityBuyMode = mode;
        $$("#realityModeRow [data-reality-mode]").forEach(function (x) {
          var on = x.getAttribute("data-reality-mode") === mode;
          x.classList.toggle("is-active", on);
          x.setAttribute("aria-pressed", on ? "true" : "false");
        });
        var label = { auto: "推荐优先", priority: "只按推荐", cost: "价格优先" }[mode] || mode;
        toast("现实升级购买模式：" + label);
      });
    });

    // 预测矩阵：代理侧是独立命令 setPredictAuto（不进 setFunction 的六项表），
    // 所以大按钮与侧栏一键启动各自绑一条，命令与其它函数不同、交互与它们一致。
    ["#fnBigToggle-autoPredict", "#quickTogglePredict"].forEach(function (sel) {
      var btn = $(sel);
      if (!btn) return;
      btn.addEventListener("click", function (e) {
        e.stopPropagation();               // 侧栏按钮别冒泡到次级标签（否则顺带切视图）
        if (btn.disabled) return;          // 未连接游戏时不可用
        var on = !fnOn.autoPredict;
        fnOn.autoPredict = on;
        syncFnToggle("autoPredict", on, true, lastAgentStatus, null);
        send({ type: "agent", command: "setPredictAuto", value: on ? "true" : "false" });
        toast((on ? "已开启：" : "已关闭：") + FN_NAME.autoPredict);
      });
    });

    var floor = $("#darwinFloor");
    if (floor) {
      floor.addEventListener("change", function () {
        send({ type: "agent", command: "setDarwinFloor", value: String(parseInt(floor.value, 10) || 0) });
      });
    }

    bindSwitch("#dryRunToggle", function (on) {
      send({ type: "agent", command: "setAutoDryRun", value: on ? "true" : "false" });
    });
  }

  /** 绑定一个开关：点击 label 内的 input 即触发，并同步 aria-checked */
  function bindSwitch(id, onChange) {
    var label = $(id);
    if (!label) return;
    var input = label.querySelector('input[type="checkbox"]');
    if (!input) return;
    setSwitch(id, input.checked);
    input.addEventListener('change', function () {
      label.setAttribute('aria-checked', input.checked ? 'true' : 'false');
      onChange(input.checked);
    });
  }

  /** 同步一个开关的可见态与可断言态（label 承载 aria-checked，input 承载值） */
  function setSwitch(id, on) {
    var label = $(id);
    if (!label) return;
    var input = label.querySelector('input[type="checkbox"]');
    if (input) input.checked = !!on;
    label.setAttribute('aria-checked', on ? 'true' : 'false');
  }

  /** 生命 / 文明购买顺序：manual / cost / efficiency（值不是数字，不能复用 setSegment）。 */
  function setGardenOrderUI(mode) {
    var m = (mode === "cost" || mode === "efficiency") ? mode : "manual";
    $$("#gardenOrderSeg [data-order]").forEach(function (b) {
      var on = b.getAttribute("data-order") === m;
      b.classList.toggle("is-active", on);
      b.setAttribute("aria-pressed", on ? "true" : "false");
    });
  }

  function setSegmentAmount(amt) {
    $$("#gardenAmountSeg [data-amount]").forEach(function (b) {
      var on = parseInt(b.getAttribute("data-amount"), 10) === amt;
      b.classList.toggle("is-active", on);
      b.setAttribute("aria-pressed", on ? "true" : "false");
    });
  }

  /** 「上次同步」文案：有记录显示时间与增删数，「已同步」/「无变化」之外把原因接在后面 */
  function formatGardenSyncText(s) {
    var last = s && s.garden_sync_last ? String(s.garden_sync_last) : "";
    if (!last) return "尚未同步";

    var text = last +
      " · +" + formatInt(s.garden_sync_added || 0) +
      " / -" + formatInt(s.garden_sync_removed || 0) +
      " · 共 " + formatInt(s.garden_sync_total || 0) + " 项";

    var reason = s.garden_sync_reason ? String(s.garden_sync_reason) : "";
    if (reason && reason !== "已同步" && reason !== "无变化") text += " · " + reason;
    return text;
  }

  /**
   * 立即同步：先置「同步中…」，3 秒后恢复并用现有 loadGardenList() 重拉列表。
   * 防重入用闭包标志而不是 btn.disabled —— setFnBodyEnabled() 每轮 status 都会把
   * 参数区里的 button.disabled 一律清成 false，靠它拦不住连点。
   */
  function bindGardenSyncNow() {
    var btn = $("#gardenSyncNow");
    if (!btn) return;
    var syncing = false;
    btn.addEventListener("click", function () {
      if (syncing) return;
      syncing = true;
      var old = btn.textContent;
      btn.disabled = true;
      btn.textContent = "同步中…";
      send({ type: "agent", command: "syncGardenList", value: "" });
      setTimeout(function () {
        if (typeof loadGardenList === "function") loadGardenList();
        btn.textContent = old;
        btn.disabled = false;
        syncing = false;
      }, 3000);
    });
  }

  /* ========================================================================
     生命 / 文明逐项购买配置
     ====================================================================== */

  /**
   * 逐项配置状态。
   * - rows：当前分页拿到的条目（type / name / owned）
   * - cfg：type -> { a:数量, c:上限, s:是否选中, o:次序 }，与游戏侧 GardenItemCfg 对应
   * - saved：已下发到代理的配置副本，用于脏检查
   */
  var gardenState = {
    group: 'life',
    page: 0,
    pageSize: 100,
    total: 0,
    pages: 0,
    rows: [],
    query: '',
    cfg: {},
    saved: {},
    groupTypes: { life: {}, civ: {} },
    loading: false
  };

  /** 默认数量跟随全局：a=0 表示沿用「自动购买」页的设置 */
  function gardenDefaults() {
    return { a: 0, c: 0, s: true, o: 0 };
  }

  function gardenCfgFor(type) {
    var c = gardenState.cfg[type];
    if (!c) {
      c = gardenDefaults();
      gardenState.cfg[type] = c;
    }
    return c;
  }

  /** 序列化为代理认识的紧凑 JSON：{"type":{"a":N,"c":N,"s":bool,"o":N}} */
  function gardenSerialize(src) {
    var out = [];
    var keys = Object.keys(src);
    for (var i = 0; i < keys.length; i++) {
      var c = src[keys[i]];
      out.push('"' + keys[i] + '":{"a":' + (c.a | 0) +
               ',"c":' + (c.c | 0) +
               ',"s":' + (c.s ? 'true' : 'false') +
               ',"o":' + (c.o | 0) + '}');
    }
    return '{' + out.join(',') + '}';
  }

  function gardenIsDirty() {
    return gardenSerialize(gardenState.cfg) !== gardenSerialize(gardenState.saved);
  }

  function gardenUpdateDirty() {
    var hint = $('#gardenDirtyHint');
    if (hint) hint.hidden = !gardenIsDirty();
  }

  /**
   * 拉取一页列表。走 agent 命令 gardenList，
   * 代理回的 payload 形如 "META\ttotal\tpages\tpage\tgroup\n类型\t名称\t已拥有..."。
   */
  function loadGardenList() {
    if (gardenState.loading) return;
    gardenState.loading = true;
    var body = $('#gardenBody');
    if (body) body.innerHTML = '<tr class="empty-row"><td colspan="6">载入中…</td></tr>';

    send({ type: 'agent', command: 'gardenList',
           value: gardenState.group + ',' + gardenState.page + ',' + gardenState.pageSize });
  }

  /** 宿主把 gardenList 的 payload 以 agentData 消息推回来 */
  function applyGardenData(payload) {
    gardenState.loading = false;

    var lines = String(payload || '').split('\n');
    var m = (lines.shift() || '').split('\t');
    // 头部：META / total / pages / page / group
    gardenState.total = m.length > 1 ? (parseInt(m[1], 10) || 0) : 0;
    gardenState.pages = m.length > 2 ? (parseInt(m[2], 10) || 0) : 0;
    var page = m.length > 3 ? (parseInt(m[3], 10) || 0) : 0;
    if (page !== gardenState.page) gardenState.page = page;

    var rows = [];
    for (var i = 0; i < lines.length; i++) {
      var f = lines[i].split('\t');
      if (f.length < 2) continue;
      rows.push({ type: f[0], name: f[1], owned: f[2] || '0' });
    }
    gardenState.rows = rows;

    // 记住本页属于哪个分组，按组统计「已选」时用
    var group = m.length > 4 && m[4] ? m[4] : gardenState.group;
    var seen = gardenState.groupTypes[group];
    if (!seen) { seen = {}; gardenState.groupTypes[group] = seen; }
    for (var s = 0; s < rows.length; s++) seen[rows[s].type] = 1;

    // 已保存配置里有的条目沿用，其余给默认值
    for (var j = 0; j < rows.length; j++) {
      var t = rows[j].type;
      if (!gardenState.cfg[t]) {
        gardenState.cfg[t] = gardenState.saved[t]
          ? JSON.parse(JSON.stringify(gardenState.saved[t])) : gardenDefaults();
      }
    }

    renderGarden();
  }

  function gardenFiltered() {
    var q = gardenState.query.trim().toLowerCase();
    if (!q) return gardenState.rows;
    return gardenState.rows.filter(function (r) {
      return String(r.type).toLowerCase().indexOf(q) >= 0 ||
             String(r.name).toLowerCase().indexOf(q) >= 0;
    });
  }

  function renderGarden() {
    var rows = gardenFiltered();
    var body = $('#gardenBody');
    var cnt = $('#gardenCount');

    if (cnt) {
      // 只统计当前分组已载入过的条目，避免把另一分组的选择算进来
      var selected = 0;
      var seen = gardenState.groupTypes[gardenState.group] || {};
      var keys = Object.keys(seen);
      for (var i = 0; i < keys.length; i++) {
        var cc = gardenState.cfg[keys[i]];
        if (!cc) { cc = gardenState.saved[keys[i]]; }
        if (cc && cc.s) selected++;
      }
      cnt.textContent = '共 ' + gardenState.total + ' 项 · 已选 ' + selected + ' 项' +
                        (gardenState.query ? '（筛选中）' : '');
    }

    if (!rows.length) {
      if (body) {
        body.innerHTML = '<tr class="empty-row"><td colspan="6">' +
          (gardenState.total ? '没有匹配的条目' : '尚未载入，或当前分组没有已解锁的条目') + '</td>';
      }
    } else if (body) {
      body.innerHTML = rows.map(function (r) {
        var c = gardenCfgFor(r.type);
        return '<tr data-garden="' + esc(r.type) + '">' +
          '<td class="g-col-check"><input type="checkbox" class="g-check" data-probe' +
              (c.s ? ' checked' : '') + ' aria-label="选择 ' + esc(r.name) + '"></td>' +
          '<td><span class="g-name" data-tip="' + esc(r.type) + '">' + esc(r.name) + '</span>' +
              '<span class="g-type">' + esc(r.type) + '</span></td>' +
          '<td class="num">' + esc(formatNumber(r.owned)) + '</td>' +
          '<td class="num"><input type="number" class="g-input g-amount" min="-1" step="1" value="' + c.a + '" data-probe aria-label="数量"></td>' +
          '<td class="num"><input type="number" class="g-input g-cap" min="0" step="1" value="' + c.c + '" data-probe aria-label="上限"></td>' +
          '<td class="num"><input type="number" class="g-input g-order" min="0" step="1" value="' + c.o + '" data-probe aria-label="次序"></td>' +
        '</tr>';
      }).join('');
    }

    var pageCount = Math.max(1, gardenState.pages || 1);
    $('#gardenPageInfo').textContent = '第 ' + (gardenState.page + 1) + ' / ' + pageCount + ' 页';
    $('#gardenPrev').disabled = gardenState.page <= 0;
    $('#gardenNext').disabled = gardenState.page >= pageCount - 1;

    var all = $('#gardenCheckAll');
    if (all) all.checked = rows.length > 0 && rows.every(function (r) { return gardenCfgFor(r.type).s; });

    var scope = $('#gardenScopeHint');
    if (scope) scope.textContent = gardenState.group === 'life' ? '生命' : '文明';

    gardenUpdateDirty();
  }

  function initGardenView() {
    $$('#gardenGroupSeg [data-garden-group]').forEach(function (btn) {
      btn.addEventListener('click', function () {
        var g = btn.getAttribute('data-garden-group');
        if (g === gardenState.group) return;
        gardenState.group = g;
        gardenState.page = 0;
        $$('#gardenGroupSeg [data-garden-group]').forEach(function (b) {
          var on = b === btn;
          b.classList.toggle('is-active', on);
          b.setAttribute('aria-pressed', on ? 'true' : 'false');
        });
        loadGardenList();
      });
    });

    var search = $('#gardenSearch');
    if (search) {
      search.addEventListener('input', function () {
        gardenState.query = search.value || '';
        renderGarden();
      });
    }

    var size = $('#gardenPageSize');
    if (size) {
      size.addEventListener('change', function () {
        gardenState.pageSize = parseInt(size.value, 10) || 100;
        gardenState.page = 0;
        loadGardenList();
      });
    }

    $('#gardenPrev').addEventListener('click', function () {
      if (gardenState.page > 0) { gardenState.page--; loadGardenList(); }
    });
    $('#gardenNext').addEventListener('click', function () {
      if (gardenState.page < (gardenState.pages || 1) - 1) { gardenState.page++; loadGardenList(); }
    });

    // 表内输入：写进内存并刷新脏标记，不立刻下发
    var body = $('#gardenBody');
    if (body) {
      body.addEventListener('change', function (e) {
        var tr = e.target.closest ? e.target.closest('tr[data-garden]') : null;
        if (!tr) return;
        var type = tr.getAttribute('data-garden');
        var c = gardenCfgFor(type);
        if (e.target.classList.contains('g-check')) {
          c.s = e.target.checked;
        } else if (e.target.classList.contains('g-amount')) {
          c.a = Math.max(0, parseInt(e.target.value, 10) || 0);
        } else if (e.target.classList.contains('g-cap')) {
          c.c = Math.max(0, parseInt(e.target.value, 10) || 0);
        } else if (e.target.classList.contains('g-order')) {
          c.o = Math.max(0, parseInt(e.target.value, 10) || 0);
        } else {
          return;
        }
        renderGarden();
      });
    }

    var all = $('#gardenCheckAll');
    if (all) {
      all.addEventListener('change', function () {
        var rows = gardenFiltered();
        rows.forEach(function (r) { gardenCfgFor(r.type).s = all.checked; });
        renderGarden();
      });
    }

    var selAll = $('#gardenSelectAll');
    if (selAll) {
      selAll.addEventListener('click', function () {
        gardenState.rows.forEach(function (r) { gardenCfgFor(r.type).s = true; });
        renderGarden();
      });
    }
    var selNone = $('#gardenSelectNone');
    if (selNone) {
      selNone.addEventListener('click', function () {
        gardenState.rows.forEach(function (r) { gardenCfgFor(r.type).s = false; });
        renderGarden();
      });
    }

    var apply = $('#gardenApply');
    if (apply) {
      apply.addEventListener('click', function () {
        gardenState.saved = JSON.parse(gardenSerialize(gardenState.cfg));
        send({ type: 'agent', command: 'setGardenConfig',
               value: gardenSerialize(gardenState.cfg) });
        gardenUpdateDirty();
        toast('已应用生命 / 文明配置');
      });
    }
  }

  function switchView(name) {
    if (!VIEW_META[name]) return;
    name = resolveView(name);        // 「函数」→ 默认展开它的第一个工具
    state.view = name;

    var parent = parentNavOf(name);
    $$('.nav-item').forEach(function (b) {
      b.classList.toggle('is-active', b.getAttribute('data-view') === parent);
      // 次级标签所在的一级标签始终展开（当前只有「函数」，常显不折叠）
      b.classList.toggle('has-sub-open', b.getAttribute('data-view') === parent && !!VIEW_SUB[parent]);
    });
    // 次级标签自身的选中态
    $$('.nav-sub-item').forEach(function (b) {
      b.classList.toggle('is-active', b.getAttribute('data-view') === name);
    });
    $$('.view').forEach(function (v) {
      // 带 hidden 的视图（概览 / 道具 / 计时器）已从界面摘除，永远不点亮
      var reachable = !v.hasAttribute('hidden');
      v.classList.toggle('is-active', reachable && v.getAttribute('data-view') === name);
    });

    $('#viewTitle').textContent = VIEW_META[name].title;
    $('#viewSub').textContent = VIEW_META[name].sub;

    // 进入特定视图时的刷新动作
    if (isFunctionView(name) || name === 'stats') send({ type: 'agent', command: 'refreshStatus' });
    if (name === 'garden') loadGardenList();
    if (name === 'timers') renderTimers();
    if (name === 'news') { renderAppInfo(); renderUpdateText(); renderChangelog(); }

    // 切换视图后把内容区滚回顶部：
    // 从长页面（如道具表）切到短页面时，残留的滚动位置会让新页面从中段开始显示，
    // 元素还会被判为 offscreen，导致测试点击落空。
    var content = $('.content');
    if (content) content.scrollTop = 0;

    // 视图切换后元素位置全变了，重新上报一份探针，外部测试脚本才拿得到当前页的坐标
    scheduleProbe('view:' + name);
  }

  /* ========================================================================
     四、概览页
     ====================================================================== */

  var COUNT_LABELS = {
    metaVars: 'metaVars（元变量）',
    customVars: 'customVars（自定义变量）',
    mainItems: 'mainItems（主进化道具）',
    dinoItems: 'dinoItems（恐龙时代）',
    beyondItems: 'beyondItems（超越时代）',
    eventItems: 'eventItems（活动道具）',
    timers: 'timers（计时器）',
    stateVars: 'stateVars（状态变量）',
    mainRanks: 'mainRanks（主线等级）',
    dinoRanks: 'dinoRanks（恐龙等级）',
    beyondRanks: 'beyondRanks（超越等级）',
    eventRanks: 'eventRanks（活动等级）'
  };

  /** 当前载入的存档（单存档模型） */
  function activeSave() { return state.save; }

  function renderOverview() {
    var sv = activeSave();

    // —— 顶部统计卡片 ——
    if (sv) {
      var totalEntries = sv.items ? sv.items.length : 0;
      var ownedCount = sv.items ? sv.items.filter(function (it) {
        var p = parseBig(it.owned);
        return p && (p.m !== 0);
      }).length : 0;

      $('#statEntries').textContent = formatInt(totalEntries);
      $('#statEntriesSub').textContent = '含 ' + formatInt(countGroups(sv.items)) + ' 个分类';
      $('#statOwned').textContent = formatInt(ownedCount);
      $('#statOwnedSub').textContent = totalEntries
        ? '解锁率 ' + (ownedCount / totalEntries * 100).toFixed(1) + '%'
        : 'owned > 0 的道具';
      $('#statEvo').textContent = (sv.bank && sv.bank.evo) ? formatNumber(sv.bank.evo) : '—';
      $('#statEvoSub').textContent = (sv.bank && sv.bank.evo) ? '熵 / 进化点' : '存档中无 EVO 字段';
    } else {
      $('#statEntries').textContent = '—';
      $('#statEntriesSub').textContent = '尚未载入存档';
      $('#statOwned').textContent = '—';
      $('#statOwnedSub').textContent = 'owned > 0 的道具';
      $('#statEvo').textContent = '—';
      $('#statEvoSub').textContent = '熵 / 进化点';
    }

    renderConnUI();

    // —— 存档文件信息 ——
    if (sv) {
      var pathEl = $('#metaPath');
      pathEl.textContent = sv.path || '—';
      pathEl.setAttribute('data-tip', sv.path || '');
      $('#metaSize').textContent = formatBytes(sv.size) + (sv.size ? '（' + formatInt(sv.size) + ' 字节）' : '');
      $('#metaMtime').textContent = sv.mtime || '—';
      var sha = sv.sha1 || '';
      $('#metaSha1').textContent = sha ? sha.slice(0, 12) + '…' : '—';
      $('#metaSha1').setAttribute('data-tip', sha || '');
    } else {
      $('#metaPath').textContent = '—';
      $('#metaSize').textContent = '—';
      $('#metaMtime').textContent = '—';
      $('#metaSha1').textContent = '—';
    }

    // —— 分类计数表 ——
    var body = $('#overviewCounts');
    if (sv && sv.counts) {
      var rows = Object.keys(COUNT_LABELS).map(function (k) {
        var v = sv.counts[k];
        if (v === undefined || v === null) return '';
        return '<tr><td>' + esc(COUNT_LABELS[k]) + '</td>' +
               '<td class="num">' + esc(formatInt(v)) + '</td></tr>';
      }).join('');
      body.innerHTML = rows || '<tr class="empty-row"><td colspan="2">存档中没有计数信息</td></tr>';
    } else {
      body.innerHTML = '<tr class="empty-row"><td colspan="2">尚未载入存档</td></tr>';
    }
  }

  /** 统计道具涉及多少个分类 */
  function countGroups(items) {
    if (!items) return 0;
    var set = {};
    items.forEach(function (it) { set[it.group] = 1; });
    return Object.keys(set).length;
  }

  /** 顶部连接状态徽章 + 概览页的连接卡片 */
  function renderConnUI() {
    var on = !!state.connected;
    var badge = $('#connBadge');
    badge.classList.toggle('is-on', on);
    $('#connText').textContent = on ? '已连接游戏' : '未连接';

    $('#statConn').textContent = on ? '已连接' : '未连接';
    $('#statConn').style.color = on ? 'var(--ok)' : '';
    $('#statConnSub').textContent = on
      ? (state.agent.running ? '代理运行中 · ' + state.agent.rate + ' 次/秒' : '代理已停止')
      : '未检测到游戏进程';

    var about = $('#aboutHost');
    if (about) about.textContent = host ? '已连接到 WebView2 宿主' : '未检测到 WebView2 宿主';
    var src = $('#aboutSource');
    if (src) src.textContent = IS_PREVIEW ? 'mock.js（预览数据）' : '宿主实时数据';
  }

  /* ========================================================================
     五、道具页
     ====================================================================== */

  // 道具数据源版本号：每次载入/清除存档时自增，用于道具列表缓存失效
  var itemsVersion = 0;

  function currentItemsSource() {
    var sv = state.save;
    return sv && sv.items ? sv.items : [];
  }

  /**
   * 过滤 + 排序后的完整结果集。
   * 2500+ 条目下，排序成本不低，这里按「数据源版本 + 过滤条件 + 排序条件」做缓存，
   * 同一批参数在翻页时只会计算一次。
   */
  var itemCache = { key: '', list: [] };

  function itemsCacheKey() {
    // 数据源用一个自增版本号标记，避免每次拼接 item id 造成额外开销
    return [itemsVersion, state.itemQuery, state.itemGroup,
            state.itemOnlyOwned ? 1 : 0, state.sortKey, state.sortDir].join('|');
  }

  function computeItems() {
    var key = itemsCacheKey();
    if (itemCache.key === key) return itemCache.list;

    var src = currentItemsSource();
    var q = state.itemQuery.trim().toLowerCase();
    var grp = state.itemGroup;
    var onlyOwned = state.itemOnlyOwned;

    var out = src.filter(function (it) {
      if (grp !== 'all' && it.group !== grp) return false;
      if (onlyOwned) {
        var p = parseBig(it.owned);
        if (!p || p.m === 0) return false;
      }
      if (q && String(it.id).toLowerCase().indexOf(q) < 0) return false;
      return true;
    });

    var sk = state.sortKey;
    var dir = state.sortDir === 'asc' ? 1 : -1;

    out.sort(function (a, b) {
      var r;
      if (sk === 'owned') {
        r = compareBig(a.owned, b.owned);
      } else if (sk === 'ownedExponent' || sk === 'progress' || sk === 'automationLevel') {
        var na = Number(a[sk]) || 0;
        var nb = Number(b[sk]) || 0;
        r = na - nb;
      } else {
        r = String(a[sk]).localeCompare(String(b[sk]));
      }
      if (r === 0) r = String(a.id).localeCompare(String(b.id));   // 稳定排序
      return r * dir;
    });

    itemCache = { key: key, list: out };
    return out;
  }

  function renderItems() {
    var list = computeItems();
    var total = list.length;
    var pageSize = state.pageSize;
    var pageCount = Math.max(1, Math.ceil(total / pageSize));

    if (state.page > pageCount) state.page = pageCount;
    if (state.page < 1) state.page = 1;

    var start = (state.page - 1) * pageSize;
    var rows = list.slice(start, start + pageSize);

    var body = $('#itemBody');
    if (!rows.length) {
      var src = currentItemsSource();
      body.innerHTML = '<tr class="empty-row"><td colspan="6">' +
        (src.length ? '没有匹配的道具' : '尚未载入存档') + '</td></tr>';
    } else {
      body.innerHTML = rows.map(function (it) {
        var ownedP = parseBig(it.owned);
        var ownedCls = (ownedP && ownedP.m !== 0) ? '' : ' style="color:var(--text-3)"';
        return '<tr>' +
          '<td class="mono-cell">' + esc(it.id) + '</td>' +
          '<td>' + esc(it.group) + '</td>' +
          '<td class="num"' + ownedCls + ' title="' + esc(it.owned) + '">' + esc(formatNumber(it.owned)) + '</td>' +
          '<td class="num">' + esc(it.ownedExponent) + '</td>' +
          '<td class="num">' + esc(formatNumber(it.progress)) + '</td>' +
          '<td class="num">' + esc(it.automationLevel) + '</td>' +
        '</tr>';
      }).join('');
    }

    $('#itemCount').textContent = '共 ' + formatInt(total) + ' 条' +
      (total !== currentItemsSource().length ? '（已筛选）' : '');
    $('#pageInfo').textContent = '第 ' + state.page + ' / ' + pageCount + ' 页';
    $('#pagePrev').disabled = state.page <= 1;
    $('#pageNext').disabled = state.page >= pageCount;

    // 表头排序标记
    $$('#itemTable th.sortable').forEach(function (th) {
      var k = th.getAttribute('data-sort');
      th.classList.toggle('sorted-asc', k === state.sortKey && state.sortDir === 'asc');
      th.classList.toggle('sorted-desc', k === state.sortKey && state.sortDir === 'desc');
    });
  }

  /* ========================================================================
     七、计时器页
     ====================================================================== */

  // .NET DateTime.Ticks：1 秒 = 10^7 ticks
  var TICKS_PER_SECOND = 10000000n;

  // .NET ticks 的纪元是 0001-01-01，而 Unix 纪元(1970-01-01)对应的 ticks 就是下面这个常量。
  // 换算当前时间必须补上这段偏移，否则 elapsed 会算成巨大的负数，
  // 所有计时器都会被误判为「基准未知」。
  var DOTNET_EPOCH_TICKS = 621355968000000000n;

  function renderTimers() {
    var list = state.timers || [];
    var body = $('#timerBody');
    $('#timerCount').textContent = '共 ' + formatInt(list.length) + ' 个计时器';

    if (!list.length) {
      body.innerHTML = '<tr class="empty-row"><td colspan="5">尚未载入存档</td></tr>';
      return;
    }

    body.innerHTML = list.map(function (t, i) {
      return '<tr data-timer="' + i + '">' +
        '<td class="mono-cell">' + esc(t.id) + '</td>' +
        '<td class="num mono-cell">' + esc(String(t.startTime)) + '</td>' +
        '<td class="num mono-cell">' + esc(String(t.duration)) + '</td>' +
        '<td class="timer-remain">—</td>' +
        '<td><div class="progress-bar"><span class="progress-fill"></span></div>' +
        '<span class="progress-text"></span></td>' +
      '</tr>';
    }).join('');

    tickTimers();
  }

  /**
   * 计算单个计时器的剩余 ticks（BigInt 安全）。
   * 返回 { remain, dur, elapsed, stale } —— stale 表示 startTime 的时间基准
   * 与 .NET ticks 不匹配（存档里出现过来自未来的超大值），此时不臆造进度。
   */
  function timerRemain(t) {
    var start = toBigIntSafe(t.startTime);
    var dur = toBigIntSafe(t.duration);
    if (start === null || dur === null || dur <= 0n) return null;

    var nowTicks = BigInt(Date.now()) * 10000n + DOTNET_EPOCH_TICKS;   // 当前时间 → .NET ticks
    var elapsed = nowTicks - start;

    // startTime 落在未来超过一年：说明该存档用的是别的时间基准，
    // 此时只显示时长，不显示一个错误的倒计时。
    var oneYearTicks = 365n * 24n * 3600n * 10000000n;
    if (elapsed < -oneYearTicks) {
      return { remain: dur, dur: dur, elapsed: 0n, stale: true };
    }

    if (elapsed < 0n) elapsed = 0n;

    var remain = dur - elapsed;
    if (remain < 0n) remain = 0n;

    return { remain: remain, dur: dur, elapsed: elapsed, stale: false };
  }

  /** 把 ticks 差格式化为「1天2小时3分4秒」 */
  function formatDuration(ticksBig) {
    var totalSec = Number(ticksBig / TICKS_PER_SECOND);   // 已足够显示，不需要更高精度
    if (!isFinite(totalSec) || totalSec < 0) return '—';

    var d = Math.floor(totalSec / 86400);
    var h = Math.floor((totalSec % 86400) / 3600);
    var m = Math.floor((totalSec % 3600) / 60);
    var s = Math.floor(totalSec % 60);

    if (d > 0) return d + '天' + h + '小时';
    if (h > 0) return h + '小时' + m + '分';
    if (m > 0) return m + '分' + s + '秒';
    return s + '秒';
  }

  /** 每秒刷新一次剩余时间与进度条（只改单元格，不重建表格） */
  function tickTimers() {
    var list = state.timers || [];
    if (!list.length) return;

    list.forEach(function (t, i) {
      var row = document.querySelector('tr[data-timer="' + i + '"]');
      if (!row) return;

      var info = timerRemain(t);
      var remainCell = $('.timer-remain', row);
      var fill = $('.progress-fill', row);
      var text = $('.progress-text', row);

      if (!info) {
        if (remainCell) remainCell.textContent = '—';
        return;
      }

      // 时间基准不匹配：只显示总时长，不显示会误导的倒计时
      if (info.stale) {
        if (remainCell) {
          remainCell.textContent = '基准未知（时长 ' + formatDuration(info.dur) + '）';
          remainCell.style.color = 'var(--text-3)';
        }
        if (fill) { fill.style.width = '0%'; fill.style.background = 'var(--text-3)'; }
        if (text) text.textContent = '—';
        return;
      }

      var pct = info.dur > 0n
        ? Math.min(100, Math.max(0, Number(info.elapsed * 10000n / info.dur) / 100))
        : 100;

      if (remainCell) {
        remainCell.textContent = info.remain === 0n ? '已完成' : formatDuration(info.remain);
        remainCell.style.color = info.remain === 0n ? 'var(--ok)' : '';
      }
      if (fill) {
        fill.style.width = pct.toFixed(1) + '%';
        fill.style.background = info.remain === 0n ? 'var(--ok)' : 'var(--accent)';
      }
      if (text) text.textContent = pct.toFixed(0) + '%';
    });
  }

  /* ========================================================================
     八、自动点击（代理控制）
     ====================================================================== */

  function applyAgentStatus(s) {
    state.connected = !!s.connected;
    if (s.logits !== undefined && window.updateDebugLogits) window.updateDebugLogits(s.logits);
    var a = state.agent;
    a.connected = !!s.connected;
    // 仅在宿主明确提供字段时覆盖，避免状态回退成 0
    if (s.running !== undefined) a.running = !!s.running;
    if (s.rate !== undefined) a.rate = Number(s.rate) || a.rate;
    if (s.respectLimit !== undefined) a.respectLimit = !!s.respectLimit;
    if (s.tapCount !== undefined) a.tapCount = Number(s.tapCount) || 0;
    if (s.verifiedTaps !== undefined) a.verifiedTaps = Number(s.verifiedTaps) || 0;
    if (s.notReadySkips !== undefined) a.notReadySkips = Number(s.notReadySkips) || 0;
    if (s.limitSkips !== undefined) a.limitSkips = Number(s.limitSkips) || 0;
    if (s.failCount !== undefined) a.failCount = Number(s.failCount) || 0;
    a.lastError = s.lastError || '';
    if (s.lastRate !== undefined) a.lastRate = Number(s.lastRate) || 0;
    if (s.tapTargets !== undefined) a.tapTargets = String(s.tapTargets || '');   // 实际生效的点击集合（只读展示）
    if (s.tapTargetsSelected !== undefined) a.tapTargetsSelected = String(s.tapTargetsSelected || '');
    if (s.tapProgressBar !== undefined) a.tapProgressBar = !!s.tapProgressBar;
    if (s.simType !== undefined) a.simType = String(s.simType || '');
    if (s.simSkips !== undefined) a.simSkips = Number(s.simSkips) || 0;
    if (s.bankALog10 !== undefined) a.bankALog10 = String(s.bankALog10 || '');
    if (s.bankLog10 !== undefined) a.bankLog10 = String(s.bankLog10 || '');
    if (s.currencyNames !== undefined) a.currencyNames = String(s.currencyNames || '');
    if (s.currencyApplicable !== undefined) a.currencyApplicable = String(s.currencyApplicable || '');
    if (s.currencyCount !== undefined) a.currencyCount = Number(s.currencyCount) || 0;
    if (s.banks !== undefined) a.banks = String(s.banks || '');

    renderAgent();
    renderConnUI();
    applyAutoStatus(s);
  }

  /**
   * 点击货币清单（可多选）。
   * 数据源优先级：
   *   1) banks（"熵 1.61e168;想法 2.57e152"）——宿主已按当前模拟过滤好，直接按 ; 拆即可；
   *   2) banks 为空时退回 currencyNames（"evo=熵,idea=想法"）+ bankLog10（"evo:1.61e168,…"），
   *      再用 currencyApplicable / currencyCount 限定范围。
   * 每个条目带 data-currency-key（evo/idea/sci/dino），点击切换选中并把多选串发给插件。
   * 选中态来自 tapTargetsSelected（空 = 全部适用）。
   * 每 0.5 秒会跑一次，所以用「签名相同就不重建 DOM」的方式省掉无意义重排。
   */
  var lastCurrencyKey = null;

  function renderCurrencies(a) {
    var listEl = $('#currencyList');
    if (!listEl) return;

    var connected = !!a.connected;
    var banksRaw = String(a.banks === undefined || a.banks === null ? '' : a.banks);
    var namesRaw = String(a.currencyNames || '');
    var mapRaw = String(a.bankLog10 || '');
    var selectedRaw = String(a.tapTargetsSelected || '');
    var key = (connected ? '1' : '0') + '|' + banksRaw + '|' + namesRaw + '|' + mapRaw +
      '|' + String(a.currencyApplicable || '') + '|' + String(a.currencyCount || 0) +
      '|' + selectedRaw;
    if (key === lastCurrencyKey) return;
    lastCurrencyKey = key;

    var names = parseCurrencyNames(namesRaw);
    var keys = parseKeyList(a.currencyApplicable);
    var rows = [];   // [{key, name, value}]

    if (connected) {
      // 1) 首选 banks（项目既有约定：中文名由插件决定，前端只按 ; 拆）
      var bankRows = parseBanks(banksRaw);

      // 2) 兜底：banks 为空时用 currencyNames + bankLog10 组合
      if (!bankRows.length) {
        var vals = parseKeyValueMap(mapRaw);
        var k2 = keys.length ? keys : Object.keys(names);
        if (!k2.length) k2 = Object.keys(vals);
        var limit = Number(a.currencyCount) || 0;
        if (limit > 0 && k2.length > limit) k2 = k2.slice(0, limit);
        bankRows = k2.map(function (k) {
          return { name: names[k] || k, value: vals[k] || '' };
        });
      }

      // 把语义 key 配回每一行：优先按「适用 key 的中文名」匹配，配不上就按顺序
      var used = {};
      bankRows.forEach(function (r, i) {
        var matched = null;
        for (var j = 0; j < keys.length; j++) {
          var ck = keys[j];
          if (used[ck]) continue;
          if (names[ck] && names[ck] === r.name) { matched = ck; break; }
        }
        if (!matched && keys.length === bankRows.length) matched = keys[i];
        if (matched) used[matched] = true;
        rows.push({ key: matched || '', name: r.name, value: r.value });
      });
    }

    while (listEl.firstChild) listEl.removeChild(listEl.firstChild);

    if (!rows.length) {
      var empty = document.createElement('span');
      empty.className = 'currency-item is-empty';
      empty.textContent = '—';
      listEl.appendChild(empty);
      return;
    }

    var selList = parseKeyList(selectedRaw);

    rows.forEach(function (r) {
      var on = selList.length === 0 ? true : (r.key ? selList.indexOf(r.key) >= 0 : true);
      var item = document.createElement('button');
      item.type = 'button';
      item.className = 'currency-item' + (on ? ' is-on' : '');
      if (r.key) item.setAttribute('data-currency-key', r.key);
      item.setAttribute('aria-pressed', on ? 'true' : 'false');
      item.title = r.key ? ('点击切换：' + (r.name || r.key)) : (r.name || '');

      var nameEl = document.createElement('span');
      nameEl.className = 'currency-name';
      nameEl.textContent = r.name || '—';

      var valEl = document.createElement('span');
      valEl.className = 'currency-value';
      // 量级是 "1.61e168" 这种大数，交给 formatNumber 统一（取不到显示「—」）
      valEl.textContent = r.value ? formatNumber(r.value) : '—';
      if (r.value) valEl.title = String(r.value);

      item.appendChild(nameEl);
      item.appendChild(valEl);
      listEl.appendChild(item);
    });
  }

  function renderAgent() {
    var a = state.agent;
    var connected = a.connected;

    // —— 连接提示与禁用态 ——
    $('#agentNotice').hidden = connected;
    $('#agentControls').classList.toggle('is-disabled', !connected);
    $('#agentHint').textContent = connected
      ? (a.running ? '代理运行中' : '代理已停止')
      : '等待宿主连接…';

    // 主开关：与其余四个函数页共用同一颗橙色大按钮；
    // 侧栏「自动点击」标签旁的一键启动按钮也由它刷新（其余 4 个由 applyAutoStatus 统一刷新）
    syncFnToggle('autoTap', !!a.running, connected);

    // 速率控件
    var slider = $('#rateSlider');
    slider.disabled = !connected;
    if (document.activeElement !== slider) slider.value = a.rate;   // 不打断正在拖动的手
    $('#rateValue').textContent = a.rate;

    $$('#presetRow .chip').forEach(function (c) {
      c.disabled = !connected;
      c.classList.toggle('is-active', Number(c.getAttribute('data-rate')) === Number(a.rate));
    });

    // 选项
    var rl = $('#respectLimit');
    rl.disabled = !connected;
    rl.checked = a.respectLimit;

    // 自动点进度条（活动里蜜蜂那种）
    var pb = $('#progressBarAuto');
    if (pb) {
      pb.disabled = !connected;
      pb.checked = a.tapProgressBar !== false;
    }

    // 点击货币：可多选，只有当前模拟适用的货币会出现
    renderCurrencies(a);

    // 仿真徽标
    var simName = a.simType;
    var badge = $('#simBadge');
    if (badge) {
      var simText = '仿真 ' + (SIM_LABEL[simName] || '未知');
      var simTip = connected
        ? ('当前仿真：' + (SIM_LABEL[simName] || '未知') + '；不属于该仿真的货币会自动跳过')
        : '未连接游戏，无法读取当前仿真';
      if (connected && a.currencyCount > 0) simTip += '；当前 ' + a.currencyCount + ' 种货币';
      if (badge.getAttribute('data-sim') !== (simName || '')) badge.setAttribute('data-sim', simName || '');
      if (badge.textContent !== simText) badge.textContent = simText;
      if (badge.getAttribute('data-tip') !== simTip) badge.setAttribute('data-tip', simTip);
    }

    // 统计
    $('#mTapCount').textContent = formatInt(a.tapCount);
    $('#mRate').innerHTML = esc(formatInt(a.lastRate || 0)) + '<em>/s</em>';
    $('#mVerified').textContent = formatInt(a.verifiedTaps);
    $('#mNotReady').textContent = formatInt(a.notReadySkips);
    $('#mLimitSkips').textContent = formatInt(a.limitSkips);
    $('#mFail').textContent = formatInt(a.failCount);

    var errEl = $('#agentError');
    if (a.lastError) {
      errEl.hidden = false;
      errEl.textContent = '最近错误：' + a.lastError;
    } else {
      errEl.hidden = true;
      errEl.textContent = '';
    }
  }

  /* ========================================================================
     八点五、函数总览页 / 统计页
     ------------------------------------------------------------------------
     总览页：7 张卡片各带一个总开关（与各函数页的橙色大按钮同一条命令路径）
     和一个「固定」按钮（决定它是否出现在侧栏「函数」下的子标签里）。
     统计页：只读展示，数据全部来自最近一次 agentStatus。
     ====================================================================== */

  /** 函数 id → 它对应的页面（总览卡片点空白处进这里） */
  var FN_HOME_VIEW = {
    autoTap: 'agent',
    autoReward: 'reward',
    autoNanobot: 'nanobot',
    autoBuyUpgrade: 'buyupgrade',
    autoBuyGarden: 'garden',
    autoReboot: 'reboot',
    autoPredict: 'predict',
    autoEventPush: 'eventpush'
  };

  /** 总览页卡片的顺序（与侧栏子标签顺序一致） */
  var FN_HOME_IDS = [
    "autoTap", "autoReward", "autoNanobot", "autoBuyUpgrade",
    "autoBuyGarden", "autoReboot", "autoPredict", "autoEventPush"
  ];

  /** 侧栏子标签的固定状态存在这里 */
  var PIN_KEY = 'cts.pinnedFns';

  /** 读出已保存的固定状态（localStorage 不可用时保持默认：全部固定） */
  function loadPinned() {
    try {
      var raw = localStorage.getItem(PIN_KEY);
      if (!raw) return;
      var obj = JSON.parse(raw);
      if (!obj || typeof obj !== 'object') return;
      FN_HOME_IDS.forEach(function (id) {
        if (obj[id] !== undefined) state.pinnedFns[id] = !!obj[id];
      });
    } catch (err) {
      // localStorage 在 WebView2 里可能被限制，忽略即可
    }
  }

  function savePinned() {
    try {
      localStorage.setItem(PIN_KEY, JSON.stringify(state.pinnedFns));
    } catch (err) { /* 忽略 */ }
  }

  /** 单个函数的固定态同步到侧栏子标签与总览页的「固定」按钮 */
  function applyFnPin(id) {
    var pinned = !!state.pinnedFns[id];
    var tab = SUB_TAB[id];
    if (tab) {
      var item = $(tab.nav);
      if (item) item.hidden = !pinned;      // 不删 DOM：上面还挂着一键开关按钮
    }
    var pin = $("#fnHomePin-" + id);
    if (pin) {
      pin.setAttribute("aria-pressed", pinned ? "true" : "false");
      pin.classList.toggle("is-off", !pinned);
      pin.setAttribute("data-tip", pinned ? "从侧栏移除" : "固定到侧栏");
    }
  }

  /** 把全部 7 个函数的固定态刷一遍（初始化时调用） */
  function applyAllPins() {
    FN_HOME_IDS.forEach(applyFnPin);
  }

  /** 总览页每张卡片的开关与状态文字（每轮 status 刷新） */
  function applyFnHomeStatus(s) {
    var connected = !!state.agent.connected;
    var list = (s.functions && s.functions.length) ? s.functions : [];
    var byId = {};
    list.forEach(function (f) { if (f && f.id) byId[f.id] = f; });

    FN_HOME_IDS.forEach(function (id) {
      var item = byId[id] || null;
      var on = item ? !!item.on : !!fnOn[id];
      var btn = $("#fnHomeToggle-" + id);
      if (btn) {
        btn.textContent = on ? "关闭" : "开启";
        btn.disabled = !connected;
        btn.setAttribute("data-state", on ? "running" : "stopped");
        btn.setAttribute("aria-pressed", on ? "true" : "false");
        btn.classList.toggle("is-on", !!on);
        btn.setAttribute("data-tip", !connected ? "未连接游戏，不可用" : (on ? "关闭" : "开启") + FN_NAME[id]);
      }
      var st = $("#fnHomeState-" + id);
      if (st) {
        // 已暂停如实显示（宿主按非主模拟临时暂停，用户的开关设置并没变）
        st.textContent = (item && item.state) ? item.state : (on ? "运行中" : "已停止");
      }
      applyFnPin(id);
    });
  }

  /** 总览卡片的开关：命令与各函数页的橙色大按钮完全同一条路径 */
  function bindFnHomeToggles() {
    FN_HOME_IDS.forEach(function (id) {
      var btn = $("#fnHomeToggle-" + id);
      if (!btn) return;
      btn.addEventListener("click", function (e) {
        e.stopPropagation();               // 别冒泡到卡片（否则顺带进函数页）
        if (!state.agent.connected) return;
        var on = !fnOn[id];
        fnOn[id] = on;
        syncFnToggle(id, on, true, lastAgentStatus, null);
        if (id === "autoPredict") {
          // 代理侧的预测矩阵是独立命令，不进 setFunction 的六项表
          send({ type: "agent", command: "setPredictAuto", value: on ? "true" : "false" });
        } else {
          send({ type: "agent", command: "setFunction", value: JSON.stringify({ id: id, on: on }) });
        }
        if (id === "autoTap" && IS_PREVIEW) previewAgentToggle(on);
        toast((on ? "已开启：" : "已关闭：") + FN_NAME[id]);
      });
    });
  }

  /** 总览卡片的「固定」按钮：从侧栏移除 / 固定到侧栏 */
  function bindFnHomePins() {
    FN_HOME_IDS.forEach(function (id) {
      var btn = $("#fnHomePin-" + id);
      if (!btn) return;
      btn.addEventListener("click", function (e) {
        e.stopPropagation();               // 别冒泡到卡片（否则顺带进函数页）
        state.pinnedFns[id] = !state.pinnedFns[id];
        applyFnPin(id);
        savePinned();
        toast(state.pinnedFns[id] ? ("已固定到侧栏：" + FN_NAME[id]) : ("已从侧栏移除：" + FN_NAME[id]));
      });
    });
  }

  /** 卡片空白处 → 进入该函数的具体功能页面 */
  function bindFnHomeCards() {
    $$("[data-fn-home]").forEach(function (card) {
      var id = card.getAttribute("data-fn-home");
      var view = FN_HOME_VIEW[id];
      if (!view) return;
      card.addEventListener("click", function () { switchView(view); });
    });
  }

  function initFnHomeView() {
    bindFnHomeCards();
    bindFnHomeToggles();
    bindFnHomePins();
    applyAllPins();
  }

  /* ---------------------------------------------------------- 统计页 */

  /** 数字兜底：缺失 / -1 / 非数字一律显示「—」 */
  function statNum(v) {
    if (v === undefined || v === null || v === '') return '—';
    var n = Number(v);
    if (!isFinite(n) || n < 0) return '—';
    return formatNumber(n);
  }

  /** 解析代理回报的货币存量串「熵 1.61e168;想法 2.57e152」→ [{name,value}, …] */
  function parseBanks(raw) {
    var out = [];
    var s = String(raw === undefined || raw === null ? '' : raw);
    if (!s) return out;
    s.split(';').forEach(function (seg) {
      var t = seg.trim();
      if (!t) return;
      var i = t.lastIndexOf(' ');          // 按最后一个空格拆名字与数量
      if (i <= 0) { out.push({ name: t, value: '' }); return; }
      out.push({ name: t.slice(0, i).trim(), value: t.slice(i + 1).trim() });
    });
    return out;
  }

  var lastBanksRaw = null;

  /** 货币存量：罗吉特一行 + 每种货币一行，条目数变化时才重建 DOM */
  function renderStatsBanks(raw, logits) {
    var grid = $("#statsBankGrid");
    if (!grid) return;
    var lc = $("#statsLogits");
    if (lc) lc.textContent = statNum(logits);

    var key = String(raw === undefined || raw === null ? '' : raw);
    if (key === lastBanksRaw) return;
    lastBanksRaw = key;

    while (grid.children.length > 1) grid.removeChild(grid.lastElementChild);

    var rows = parseBanks(key);
    if (!rows.length) {
      var empty = document.createElement("div");
      empty.className = "stat-card";
      var ev = document.createElement("div");
      ev.className = "stat-value";
      ev.textContent = "—";
      var es = document.createElement("div");
      es.className = "stat-sub";
      es.textContent = "未连接游戏时无数据";
      empty.appendChild(ev);
      empty.appendChild(es);
      grid.appendChild(empty);
      return;
    }

    rows.forEach(function (r) {
      var card = document.createElement("div");
      card.className = "stat-card";
      var label = document.createElement("div");
      label.className = "stat-label";
      label.textContent = r.name;
      var value = document.createElement("div");
      value.className = "stat-value";
      value.textContent = r.value ? formatNumber(r.value) : "—";
      card.appendChild(label);
      card.appendChild(value);
      grid.appendChild(card);
    });
  }

  /** 统计页全部数值（每轮 status 刷新） */
  function applyStatsStatus(s) {
    s = s || {};

    // —— 当前状态 ——
    var sim = $("#statsSim");
    if (sim) sim.textContent = SIM_LABEL[s.simType] || "未知";
    var conn = $("#statsConn");
    if (conn) {
      conn.textContent = state.connected ? "已连接" : "未连接";
      conn.style.color = state.connected ? "var(--ok)" : "";
    }
    var rateEl = $("#statsRate");
    if (rateEl) rateEl.textContent = statNum(s.rate);
    var tapEl = $("#statsTap");
    if (tapEl) tapEl.textContent = statNum(s.tapCount);
    var verEl = $("#statsVerified");
    if (verEl) verEl.textContent = statNum(s.verifiedTaps);
    var failEl = $("#statsFail");
    if (failEl) failEl.textContent = statNum(s.failCount);

    // —— 货币存量 ——
    renderStatsBanks(s.banks, s.logits);

    // —— 累计数据 ——
    var up = $("#statsUpgrade");
    if (up) up.textContent = statNum(s.upgradeBought);
    var gd = $("#statsGarden");
    if (gd) gd.textContent = statNum(s.gardenBought);
    var rl = $("#statsReality");
    if (rl) rl.textContent = statNum(s.realityBought);
    var rb = $("#statsReboot");
    if (rb) rb.textContent = statNum(s.rebootCount);

    var fills = $("#statsFills");
    if (fills) {
      var fv = predictNum(s.rebootFills);
      var fn = predictNum(s.rebootFillsNeeded);
      fills.textContent = (fv === null && fn === null) ? "—"
        : (fv === null ? "—" : Math.round(fv)) + " / " + (fn === null ? "—" : Math.round(fn));
    }

    var pu = $("#statsPredictUnit");
    if (pu) pu.textContent = s.predict_unit ? String(s.predict_unit) : "—";
    var pl = $("#statsPredictLevel");
    if (pl) {
      var lv = predictNum(s.predict_level);
      var mx = predictNum(s.predict_max);
      pl.textContent = (lv === null && mx === null) ? "Lv — / —"
        : "Lv " + (lv === null ? "—" : Math.round(lv)) + " / " + (mx === null ? "—" : Math.round(mx));
    }
    var pUp = $("#statsPredictUp");
    if (pUp) pUp.textContent = statNum(s.predict_upgrades);

    var dw = $("#statsDarwin");
    if (dw) dw.textContent = statNum(s.darwinium);
    var nb = $("#statsNanobot");
    if (nb) nb.textContent = statNum(s.nanobotCharges);

    var bs = $("#statsBoost");
    if (bs) {
      var bl = Number(s.boostMinutesLeft);
      var bm = Number(s.boostMaxMinutes);
      bs.textContent = (isFinite(bl) && bl >= 0)
        ? Math.round(bl) + " / " + (isFinite(bm) && bm >= 0 ? Math.round(bm) : "—")
        : "—";
    }

    var sy = $("#statsSync");
    if (sy) sy.textContent = s.garden_sync_last ? String(s.garden_sync_last) : "尚未同步";
    var syT = $("#statsSyncTotal");
    if (syT) {
      var total = Number(s.garden_sync_total);
      syT.textContent = (isFinite(total) && total >= 0) ? ("共 " + formatNumber(total) + " 项") : "共 — 项";
    }
  }

  /* ========================================================================
     九、设置页
     ====================================================================== */

  var LS_KEY = 'cts.settings';

  function loadSettings() {
    try {
      var raw = localStorage.getItem(LS_KEY);
      if (raw) {
        var obj = JSON.parse(raw);
        if (obj.theme) state.settings.theme = obj.theme;
        if (obj.detectGame !== undefined) state.settings.detectGame = !!obj.detectGame;
        if (obj.autoLoad !== undefined) state.settings.autoLoad = !!obj.autoLoad;
        if (obj.saveDir) state.saveDir = obj.saveDir;
      }
    } catch (err) {
      // localStorage 在 WebView2 里可能被限制，忽略即可
    }
    applyTheme(state.settings.theme);
  }

  function saveSettings() {
    try {
      localStorage.setItem(LS_KEY, JSON.stringify({
        theme: state.settings.theme,
        detectGame: state.settings.detectGame,
        autoLoad: state.settings.autoLoad,
        saveDir: state.saveDir
      }));
    } catch (err) { /* 忽略 */ }
  }

  function applyTheme(theme) {
    state.settings.theme = theme;
    document.documentElement.setAttribute('data-theme', theme);

    $$('#themeSeg .segment').forEach(function (b) {
      var on = b.getAttribute('data-theme-value') === theme;
      b.classList.toggle('is-active', on);
      b.setAttribute('aria-checked', on ? 'true' : 'false');
    });
  }

  function renderSettings() {
    $('#saveDirInput').value = state.saveDir || '';
    var hint = $('#saveDirHint');
    if (hint) {
      hint.textContent = state.saveDir
        ? '当前生效：' + state.saveDir
        : '尚未设置，将使用游戏默认存档目录。';
    }
    $('#detectGame').checked = state.settings.detectGame;
    $('#autoLoad').checked = state.settings.autoLoad;
    // 版本号统一由宿主 appInfo 驱动（无宿主时用 state.appInfo 的默认 1.0.0）
    $('#aboutVersion').textContent = 'v' + state.appInfo.version;
    renderConnUI();
  }

  /* ========================================================================
     九·五、更新页与前置组件
     ------------------------------------------------------------------------
     - appInfo      → 软件名 / 版本 / 副标题（#newsAppName、#aboutVersion 等）
     - prereqStatus → 前置组件检测结果（设置页「游戏集成」卡）
     - prereqProgress → 安装过程逐条推送，只进日志页
     - updateResult → 版本检查结果，available 时插一条置顶的更新记录
     ====================================================================== */

  /** 内置更新内容（写死在前端；版本新的排前面） */
  var NEWS_RELEASES = [
    {
      version: '1.0.0',
      date: '2026-10-24',
      items: [
        '函数区支持自动重启与预测矩阵。',
        '自动升级只购买研究树内的条目，不再买表外的残留项。',
        '生命 / 文明列表改为按游戏研究树自动推导，并与配置自动同步。',
        '自动购买支持推图模式与按效率排序。',
        '“自动现实引擎”更名为“预测矩阵”，与游戏内名称一致。',
        '日志页现在同时显示插件日志，分为普通 / 详细两档，默认只显示普通日志。',
        '软件更名为 CTS AutoScript。'
      ]
    }
  ];

  /** 软件信息落地：名字、版本、副标题，全部 textContent，不拼 HTML */
  function applyAppInfo(msg) {
    state.appInfo = {
      name: msg.name || state.appInfo.name,
      version: String(msg.version || state.appInfo.version).replace(/^v/i, ''),
      subtitle: msg.subtitle || state.appInfo.subtitle
    };
    renderAppInfo();
  }

  function renderAppInfo() {
    var info = state.appInfo;
    var ver = 'v' + info.version;

    var nameEl = $('#aboutName');
    if (nameEl) nameEl.textContent = info.name;
    var aboutVer = $('#aboutVersion');
    if (aboutVer) aboutVer.textContent = ver;
    var sideVer = $('#sidebarVersion');
    if (sideVer) {
      // 红点是 #sidebarVersion 的子元素，写 textContent 会连它一起清掉，先记下状态再补回
      var oldDot = $('#sidebarVerDot');
      var dotHidden = oldDot ? oldDot.hidden : true;
      sideVer.textContent = ver;
      var dot = document.createElement('span');
      dot.className = 'ver-dot';
      dot.id = 'sidebarVerDot';
      dot.hidden = dotHidden;
      sideVer.appendChild(dot);
    }

    var nName = $('#newsAppName');
    if (nName) nName.textContent = info.name;
    var nSub = $('#newsAppSub');
    if (nSub) nSub.textContent = info.subtitle;
    var nVer = $('#newsVersion');
    if (nVer) nVer.textContent = ver;
  }

  /** 侧栏版本红点：有可用更新时亮起 */
  function setVersionDot(on) {
    var dot = $('#sidebarVerDot');
    if (dot) dot.hidden = !on;
  }

  /** 前置组件状态 → 设置页四行只读文本 */
  function applyPrereqStatus(msg) {
    state.prereq = {
      gameDir: msg.gameDir || '',
      bepinex: !!msg.bepinex,
      plugin: !!msg.plugin,
      webview2: !!msg.webview2,
      agentVersion: msg.agentVersion || '',
      message: msg.message || ''
    };
    renderPrereqStatus();
    // 安装 / 卸载流程的收尾状态也是一份日志，方便回查
    if (state.prereq.message) log('INFO', state.prereq.message);
  }

  function prereqFlagText(ok) {
    return ok ? '已安装' : '未安装';
  }

  function renderPrereqStatus() {
    var p = state.prereq;
    var dirEl = $('#setGameDir');
    if (dirEl) dirEl.textContent = p.gameDir || '未检测到游戏目录';
    var be = $('#setBepinexState');
    if (be) be.textContent = prereqFlagText(p.bepinex);
    var pl = $('#setPluginState');
    if (pl) pl.textContent = prereqFlagText(p.plugin) + (p.agentVersion ? ' · v' + p.agentVersion : '');
    var wv = $('#setWebviewState');
    if (wv) wv.textContent = prereqFlagText(p.webview2);
  }

  /** 安装过程逐条推送：只写日志页，不弹窗 */
  function applyPrereqProgress(msg) {
    var level = (msg.level || 'info').toUpperCase();
    if (level !== 'WARN' && level !== 'ERROR') level = 'INFO';
    var phase = msg.phase ? msg.phase + '：' : '';
    // 宿主侧 Prereq.Step 已经把每一行写进 HostLog（普通档），这里再记一次会全文重复，
    // 所以只在没有宿主的浏览器预览里自己补一条。
    if (IS_PREVIEW) log(level, phase + (msg.text || ''), null, true);
    if (msg.done) {
      prereqBusy = false;
      // 成功时宿主已经打过「完成：…」和「一键安装前置完成：…」，这里再补一句只是重复；
      // 失败才需要一条收尾提示（宿主那句 Result.Message 可能比 Step 文本更短）。
      if (!msg.ok) {
        log('WARN', (msg.phase || '安装') + '未完成');
        if (msg.text) toast(msg.text, 'warn');
      }
    }
  }

  /** 渲染更新内容列表：内置记录 + （有新版时）置顶一条 */
  function renderChangelog() {
    var box = $('#newsChangelog');
    if (!box) return;
    box.textContent = '';

    var list = NEWS_RELEASES.slice();
    var upd = state.update;
    if (upd && upd.state === 'available' && upd.latest) {
      list.unshift({
        version: upd.latest,
        date: '最新',
        isNew: true,
        message: upd.message || '有新版本可以更新。',
        url: upd.url || ''
      });
    }

    list.forEach(function (rel) {
      var wrap = document.createElement('div');
      wrap.className = 'news-release' + (rel.isNew ? ' is-new' : '');

      var head = document.createElement('div');
      head.className = 'news-release-head';
      var v = document.createElement('span');
      v.className = 'news-release-ver';
      v.textContent = 'v' + String(rel.version).replace(/^v/i, '');
      var d = document.createElement('span');
      d.className = 'news-release-date';
      d.textContent = rel.date || '';
      head.appendChild(v);
      head.appendChild(d);
      wrap.appendChild(head);

      if (rel.message) {
        var p = document.createElement('p');
        p.className = 'hint';
        p.textContent = rel.message;
        wrap.appendChild(p);
      }

      if (rel.items && rel.items.length) {
        var ul = document.createElement('ul');
        rel.items.forEach(function (text) {
          var li = document.createElement('li');
          li.textContent = text;
          ul.appendChild(li);
        });
        wrap.appendChild(ul);
      }

      if (rel.url) {
        var a = document.createElement('a');
        a.className = 'news-release-link';
        a.href = rel.url;
        a.target = '_blank';
        a.rel = 'noopener noreferrer';
        a.textContent = '前往下载';
        wrap.appendChild(a);
      }

      box.appendChild(wrap);
    });
  }

  /** 结果行文案（默认「尚未检查」） */
  function renderUpdateText() {
    var el = $('#newsUpdateText');
    if (!el) return;
    var upd = state.update;
    if (!upd) { el.textContent = '尚未检查'; return; }

    var cur = 'v' + String(upd.current || state.appInfo.version).replace(/^v/i, '');
    // 宿主的 message 已是完整句子（「发现新版本 1.143.1（当前 1.0.0）」），再拼前缀会重复两遍
    if (upd.state === 'available') {
      el.textContent = upd.message || ('发现新版本 v' + String(upd.latest).replace(/^v/i, '') +
        '（当前 ' + cur + '）');
    } else if (upd.state === 'latest') {
      el.textContent = upd.message || ('已是最新版本（' + cur + '）');
    } else if (upd.state === 'unconfigured') {
      el.textContent = '尚未配置更新源，请到「设置 · 关于」填写 owner/repo。';
    } else if (upd.state === 'error') {
      el.textContent = upd.message || '检查更新失败：未知错误';
    } else {
      el.textContent = upd.message || '尚未检查';
    }
  }

  function applyUpdateResult(msg) {
    endCheckUpdate();          // 收到结果即复原「检查更新」按钮
    state.update = {
      state: msg.state || 'error',
      current: msg.current || state.appInfo.version,
      latest: msg.latest || '',
      url: msg.url || '',
      message: msg.message || ''
    };

    var upd = state.update;
    setVersionDot(upd.state === 'available');
    renderUpdateText();
    renderChangelog();

    if (upd.state === 'available') {
      log('INFO', '发现新版本 v' + String(upd.latest).replace(/^v/i, '') + '，可在「更新」页查看说明。');
    } else if (upd.state === 'latest') {
      log('INFO', '已是最新版本（v' + String(upd.current).replace(/^v/i, '') + '）。');
    } else if (upd.state === 'error') {
      log('WARN', '检查更新失败：' + (upd.message || '未知错误'));
    } else if (upd.state === 'unconfigured') {
      log('WARN', '尚未配置更新源，检查更新被跳过。');
    }
  }

  /** 「检查更新」按钮的忙碌标志（闭包变量，disabled 会被 setFnBodyEnabled 清掉，不能用） */
  var checkUpdateBusy = false;
  var checkUpdateTimer = null;

  function endCheckUpdate() {
    if (checkUpdateTimer) { clearTimeout(checkUpdateTimer); checkUpdateTimer = null; }
    checkUpdateBusy = false;
    var btn = $('#newsCheckBtn');
    if (btn) { btn.textContent = '检查更新'; btn.removeAttribute('disabled'); }
  }

  function startCheckUpdate() {
    if (checkUpdateBusy) return;
    checkUpdateBusy = true;
    var btn = $('#newsCheckBtn');
    if (btn) btn.textContent = '检查中…';
    log('INFO', '正在检查更新…');

    // 预览模式没有宿主，用 mock 的结果演示整条链路
    if (IS_PREVIEW && window.CTS_MOCK && window.CTS_MOCK.updateResult) {
      setTimeout(function () {
        applyUpdateResult(window.CTS_MOCK.updateResult);
      }, 400);
      return;
    }

    send({ type: 'checkUpdate' });
    // 15 秒还没等到 updateResult 就复原按钮，避免一直卡在「检查中」
    checkUpdateTimer = setTimeout(function () {
      if (!checkUpdateBusy) return;
      endCheckUpdate();
      toast('检查更新超时，请稍后重试', 'warn');
    }, 15000);
  }

  /** 前置组件按钮的忙碌标志：安装 / 卸载同一时刻只允许一个在跑 */
  var prereqBusy = false;

  function runPrereq(payload, label) {
    if (prereqBusy) { toast('正在' + label + '，请等待当前流程结束', 'warn'); return; }
    prereqBusy = true;
    log('INFO', '开始' + label + '…');

    // 预览模式：没有宿主，只演示进度行与结束行
    if (IS_PREVIEW) {
      applyPrereqProgress({ phase: label, text: '当前是浏览器预览，不会真的改动游戏目录。', done: false });
      setTimeout(function () {
        applyPrereqProgress({ phase: label, text: '演示结束。', done: true, ok: true });
      }, 600);
      return;
    }

    send(payload);
    // prereqProgress 的 done:true 那条会解除忙碌；同时兜底 3 分钟自解锁
    setTimeout(function () { prereqBusy = false; }, 180000);
  }

  /* ========================================================================
     十、宿主数据落地
     ====================================================================== */

  function applySaveLoaded(msg) {
    var data = msg.data || {};

    state.save = {
      path: msg.path || data.path || '',
      size: data.size,
      mtime: data.mtime,
      sha1: data.sha1,
      counts: data.counts || null,
      bank: data.bank || null,
      items: Array.isArray(data.items) ? data.items : [],
      timers: Array.isArray(data.timers) ? data.timers : [],
      custom: Array.isArray(data.custom) ? data.custom : []
    };

    var sv = state.save;

    // 道具页 / 计时器页数据源
    state.items = sv.items;
    state.timers = sv.timers;
    state.page = 1;
    itemsVersion++;          // 使道具列表缓存失效

    log('INFO', '已载入存档：' + (sv.path || '(未知路径)') +
        '，条目 ' + (sv.items ? sv.items.length : 0) + ' 个，计时器 ' + (sv.timers ? sv.timers.length : 0) + ' 个');

    renderOverview();
    renderItems();
    renderTimers();
  }

  /**
   * 宿主回填存档目录（来自 pickSaveDir 或 setSaveDir 的成功响应）。
   * 只有用户没正在编辑输入框时才覆盖，避免打断输入。
   */
  function applySaveDir(msg) {
    var dir = msg && msg.value ? String(msg.value) : '';
    if (!dir) return;

    state.saveDir = dir;
    saveSettings();

    var input = $('#saveDirInput');
    if (input && document.activeElement !== input) {
      input.value = dir;
    }

    if (state.view === 'settings') renderSettings();

    var hint = $('#saveDirHint');
    if (hint) hint.textContent = dir;
  }

  /* ========================================================================
     十一、事件绑定
     ====================================================================== */

  function bindEvents() {
    /* —— 导航 —— */
    $$('.nav-item').forEach(function (btn) {
      btn.addEventListener('click', function () {
        switchView(btn.getAttribute('data-view'));
      });
    });

    /* —— 次级标签（「函数」下的自动点击）：点标签本身进设置页 —— */
    $$('.nav-sub-item').forEach(function (item) {
      item.addEventListener('click', function () {
        switchView(item.getAttribute('data-view'));
      });
      // 语义上它是 role=button，补上键盘可达性
      item.addEventListener('keydown', function (e) {
        if (e.key === 'Enter' || e.key === ' ' || e.key === 'Spacebar') {
          e.preventDefault();
          switchView(item.getAttribute('data-view'));
        }
      });
    });

    /* —— 次级标签旁的一键启动按钮在 initAutoView() 里统一绑定（6 个函数标签走 setFunction，预测矩阵走 setPredictAuto） —— */

    /* —— 概览 —— */
    $('#ovReloadBtn').addEventListener('click', function () {
      var sv = activeSave();
      if (sv && sv.path) {
        send({ type: 'loadSave', path: sv.path });
      } else {
        send({ type: 'pickFile' });
      }
    });

    $('#ovOpenBtn').addEventListener('click', function () {
      send({ type: 'pickFile' });
    });

    /* —— 道具 —— */
    var itemSearchTimer = null;
    $('#itemSearch').addEventListener('input', function (e) {
      var v = e.target.value;
      // 2600+ 条目上输入防抖，避免逐字符重排
      clearTimeout(itemSearchTimer);
      itemSearchTimer = setTimeout(function () {
        state.itemQuery = v;
        state.page = 1;
        renderItems();
      }, 120);
    });

    $('#itemGroup').addEventListener('change', function (e) {
      state.itemGroup = e.target.value;
      state.page = 1;
      renderItems();
    });

    $('#itemOnlyOwned').addEventListener('change', function (e) {
      state.itemOnlyOwned = e.target.checked;
      state.page = 1;
      renderItems();
    });

    $$('#itemTable th.sortable').forEach(function (th) {
      th.addEventListener('click', function () {
        var key = th.getAttribute('data-sort');
        if (state.sortKey === key) {
          state.sortDir = state.sortDir === 'asc' ? 'desc' : 'asc';
        } else {
          state.sortKey = key;
          // 数值列默认降序更符合直觉
          state.sortDir = (key === 'id' || key === 'group') ? 'asc' : 'desc';
        }
        state.page = 1;
        renderItems();
      });
    });

    $('#pagePrev').addEventListener('click', function () {
      if (state.page > 1) { state.page--; renderItems(); }
    });
    $('#pageNext').addEventListener('click', function () {
      var pageCount = Math.max(1, Math.ceil(computeItems().length / state.pageSize));
      if (state.page < pageCount) { state.page++; renderItems(); }
    });
    $('#pageSize').addEventListener('change', function (e) {
      state.pageSize = Number(e.target.value) || 50;
      state.page = 1;
      renderItems();
    });

    /* —— 自动点击 —— */
    var rateSlider = $('#rateSlider');
    rateSlider.addEventListener('input', function (e) {
      // 拖动时只更新数字显示，松手才发指令，避免刷屏
      $('#rateValue').textContent = e.target.value;
    });
    rateSlider.addEventListener('change', function (e) {
      setRate(Number(e.target.value));
    });

    $$('#presetRow .chip').forEach(function (chip) {
      chip.addEventListener('click', function () {
        setRate(Number(chip.getAttribute('data-rate')));
      });
    });

    $('#respectLimit').addEventListener('change', function (e) {
      state.agent.respectLimit = e.target.checked;
      send({ type: 'agent', command: 'setRespectLimit', value: e.target.checked });
      log('INFO', '遵守游戏限流：' + (e.target.checked ? '开启' : '关闭'));
    });

    /* 自动点进度条（活动里蜜蜂那种「点一下才跑条」的节点） */
    var pbToggle = $('#progressBarAuto');
    if (pbToggle) pbToggle.addEventListener('change', function (e) {
      state.agent.tapProgressBar = e.target.checked;
      send({ type: 'agent', command: 'setTapProgressBar', value: e.target.checked });
      log('INFO', '自动点进度条：' + (e.target.checked ? '开启' : '关闭'));
      toast('自动点进度条：' + (e.target.checked ? '已开启' : '已关闭'));
    });

    /* 点击货币多选：点一下切换选中；全不选 = 点全部适用货币（发空串） */
    var currencyListEl = $('#currencyList');
    if (currencyListEl) currencyListEl.addEventListener('click', function (e) {
      var btn = e.target && e.target.closest ? e.target.closest('[data-currency-key]') : null;
      if (!btn) return;
      var k = btn.getAttribute('data-currency-key');
      if (!k) return;

      var listEl2 = currencyListEl;
      var all = [];
      $$('[data-currency-key]', listEl2).forEach(function (b) {
        var kk = b.getAttribute('data-currency-key');
        if (kk) all.push(kk);
      });
      var sel = parseKeyList(state.agent.tapTargetsSelected || '');
      if (!sel.length) sel = all.slice();          // 空 = 全选，先展开成显式集合再切换
      var idx = sel.indexOf(k);
      if (idx >= 0) sel.splice(idx, 1); else sel.push(k);
      if (sel.length === all.length) sel = [];      // 回到全选就用空串表示

      var csv = sel.join(',');
      state.agent.tapTargetsSelected = csv;
      send({ type: 'agent', command: 'setTapTargets', value: csv });
      lastCurrencyKey = null;                       // 强制重绘选中态
      renderCurrencies(state.agent);
      var label = btn.querySelector('.currency-name');
      toast('点击货币：' + (csv ? csv : '全部适用'));
    });

    /* —— 日志 —— */
    $('#logClear').addEventListener('click', function () {
      clearLogs();
      send({ type: 'clearLog' });
    });

    $('#logOpenFolder').addEventListener('click', function () {
      send({ type: 'openLogFolder' });
      if (IS_PREVIEW) toast('预览模式：宿主不可用，无法打开日志目录', 'warn');
    });

    $('#logAutoScroll').addEventListener('change', function (e) {
      state.logAutoScroll = e.target.checked;
    });

    // 日志两档：普通 / 详细
    $$('#logLevelSeg [data-log]').forEach(function (b) {
      b.addEventListener('click', function () {
        setLogLevel(b.getAttribute('data-log'));
      });
    });

    /* —— 更新页 —— */
    if ($('#newsCheckBtn')) {
      $('#newsCheckBtn').addEventListener('click', function () {
        startCheckUpdate();
      });
    }

    /* —— 设置：前置组件安装 / 卸载 / 重新检测 —— */
    if ($('#prereqInstallBtn')) {
      $('#prereqInstallBtn').addEventListener('click', function () {
        runPrereq({ type: 'installPrereq' }, '安装前置组件');
      });
    }
    if ($('#prereqUninstallBtn')) {
      $('#prereqUninstallBtn').addEventListener('click', function () {
        runPrereq({ type: 'uninstallPrereq', mode: 'plugin' }, '卸载插件');
      });
    }
    if ($('#prereqUninstallAllBtn')) {
      $('#prereqUninstallAllBtn').addEventListener('click', function () {
        runPrereq({ type: 'uninstallPrereq', mode: 'all' }, '彻底卸载');
      });
    }
    if ($('#prereqRecheckBtn')) {
      $('#prereqRecheckBtn').addEventListener('click', function () {
        log('INFO', '正在重新检测前置组件…');
        send({ type: 'checkPrereq' });
      });
    }

    /* —— 设置：更新源 —— */
    if ($('#updateRepoSaveBtn')) {
      $('#updateRepoSaveBtn').addEventListener('click', function () {
        var repo = ($('#updateRepoInput').value || '').trim();
        send({ type: 'setUpdateRepo', repo: repo });
        log('INFO', repo ? '更新源已设为：' + repo : '更新源已清空');
        toast('已保存', 'ok');
      });
    }

    /* —— 调试页（默认隐藏：连点「设置」10 次解锁）—— */
    (function debugAccess() {
      var KEY = 'cts.debugUnlocked';
      var _clickCount = 0;
      var _lastClickAt = 0;

      function setUnlocked(on) {
        var nav = $('#navDebug');
        var card = $('#debugAccessCard');
        var view = document.querySelector('.view[data-view="debug"]');
        if (nav) { nav.hidden = !on; nav.style.display = on ? '' : 'none'; }
        if (card) { card.hidden = !on; card.style.display = on ? '' : 'none'; }
        if (view) view.hidden = !on;
        try { if (on) localStorage.setItem(KEY, '1'); else localStorage.removeItem(KEY); } catch (e) {}
        if (!on && state.view === 'debug') switchView('settings');
      }

      function isUnlocked() {
        try { return localStorage.getItem(KEY) === '1'; } catch (e) { return false; }
      }

      // 启动时按已保存状态恢复
      setUnlocked(isUnlocked());

      // 连点「设置」10 次解锁（相邻两次超过 1.5 秒就重新计数）
      var settingsNav = document.querySelector('.nav-item[data-view="settings"]');
      if (settingsNav) {
        settingsNav.addEventListener('click', function () {
          var now = Date.now();
          if (now - _lastClickAt > 1500) _clickCount = 0;
          _lastClickAt = now;
          _clickCount++;
          if (_clickCount >= 10) {
            _clickCount = 0;
            if (!isUnlocked()) {
              setUnlocked(true);
              if (typeof toast === 'function') toast('调试页已解锁', 'ok');
            }
          }
        });
      }

      var lockBtn = $('#debugLockBtn');
      if (lockBtn) lockBtn.addEventListener('click', function () {
        setUnlocked(false);
        if (typeof toast === 'function') toast('调试页已隐藏', 'ok');
      });
    })();

    /* —— 调试页 —— */
    (function bindDebugPage() {
      function logitsValue() {
        var input = $('#debugLogitsInput');
        return input ? input.value.trim() : '';
      }
      function sendLogits(prefix) {
        var v = logitsValue();
        if (prefix && !v) { toast('请先填入数值', 'error'); return; }
        var payload = prefix ? (prefix + ' ' + v) : '';
        send({ type: 'agent', command: 'debugLogits', value: payload });
        toast(prefix ? '已提交修改，结果见日志页' : '已发送查询', 'ok');
      }
      var q = $('#debugLogitsQuery'); if (q) q.addEventListener('click', function () { sendLogits(''); });
      var s = $('#debugLogitsSet');   if (s) s.addEventListener('click', function () { sendLogits('set'); });
      var a = $('#debugLogitsAdd');   if (a) a.addEventListener('click', function () { sendLogits('add'); });
      var send2 = $('#debugCmdSend');
      if (send2) send2.addEventListener('click', function () {
        var name = ($('#debugCmdName').value || '').trim();
        if (!name) { toast('请填命令名', 'error'); return; }
        send({ type: 'agent', command: name, value: ($('#debugCmdValue').value || '').trim() || null });
        toast('已发送：' + name, 'ok');
      });
      try { window.updateDebugLogits = function (v) {
        var el = document.querySelector('#debugLogitsLive');
        if (el && v !== undefined && v !== null && v !== '') el.textContent = '当前罗吉特 ' + v;
      }; } catch (e) {}

      /* 加速调试：开/关 4 倍，全部走插件的测试命令（不改存档、不消耗资源） */
      function boostCmd(command, label) {
        send({ type: 'agent', command: command, value: null });
        var el = $('#boostStateText');
        if (el) el.textContent = label + ' · 结果看日志页';
        toast(label + '（结果见「日志」页的 BoostStatus / PRODUCTION_RATE）', 'ok');
      }
      var bOn = $('#boostOnBtn');
      if (bOn) bOn.addEventListener('click', function () { boostCmd('debugForceBoost', '已请求开 4 倍加速'); });
      var bOff = $('#boostOffBtn');
      if (bOff) bOff.addEventListener('click', function () { boostCmd('debugClearBoost', '已请求关闭加速'); });
      var bQ = $('#boostQueryBtn');
      if (bQ) bQ.addEventListener('click', function () {
        // debugForceBoost 会顺带打印 BoostStatus / PRODUCTION_RATE，但幂等（已是 4 倍时只读不写）。
        send({ type: 'agent', command: 'debugForceBoost', value: null });
        toast('状态见「日志」页：BoostStatus / PRODUCTION_RATE（×4 时应为 4.4）', 'ok');
      });

      /* 进入指定活动 */
      var evList = $('#eventListBtn');
      if (evList) evList.addEventListener('click', function () {
        send({ type: 'agent', command: 'debugListEvents', value: null });
        toast('活动列表已发到「日志」页', 'ok');
      });
      var evEnter = $('#eventEnterBtn');
      if (evEnter) evEnter.addEventListener('click', function () {
        var key = ($('#eventKeyInput').value || '').trim();
        if (!key) { toast('请先填活动 key（可点「列出全部活动」查）', 'error'); return; }
        send({ type: 'agent', command: 'debugEnterEventKey', value: key });
        toast('已请求进入活动：' + key, 'ok');
      });
    })();

    /* —— 设置 · 游戏内插件 —— */
    function applyPluginState(msg) {
      state.pluginDir = msg.pluginDir || '';
      state.pluginDisabled = !!msg.disabled;
      var dirEl = $('#pluginDirText');
      if (dirEl) dirEl.textContent = state.pluginDir || '尚未探测到游戏目录';
      var badge = $('#pluginStateBadge');
      if (badge) badge.textContent = state.pluginDisabled ? '已停用（下次启动生效）' : '已启用';
      var btn = $('#togglePluginBtn');
      if (btn) {
        btn.disabled = !state.pluginDir;
        btn.textContent = state.pluginDisabled ? '启用插件' : '停用插件';
        btn.classList.toggle('btn-ghost', !!state.pluginDisabled);
      }
    }
    try { window.applyPluginState = applyPluginState; } catch (e) {}

    var dirSave = $('#pluginGameDirSave');
    if (dirSave) dirSave.addEventListener('click', function () {
      var v = ($('#pluginGameDirInput').value || '').trim();
      if (!v) { toast('请填游戏目录', 'error'); return; }
      send({ type: 'setGameDir', value: v });
      toast('已提交游戏目录', 'ok');
    });

    var togglePluginBtn = $('#togglePluginBtn');
    if (togglePluginBtn) {
      togglePluginBtn.addEventListener('click', function () {
        var enable = !!state.pluginDisabled;   // 当前停用 → 点它表示启用
        send({ type: 'setPluginEnabled', value: enable ? 'true' : 'false' });
        toast(enable ? '正在启用游戏内插件…' : '正在停用游戏内插件…', 'ok');
      });
    }

    /* —— 设置 —— */
    $('#pickSaveDirBtn').addEventListener('click', function () {
      send({ type: 'pickSaveDir' });
      if (IS_PREVIEW && window.CTS_MOCK) {
        state.saveDir = window.CTS_MOCK.saveDir;
        renderSettings();
        toast('预览模式：已填入示例存档目录', 'ok');
      }
    });

    $('#applySaveDirBtn').addEventListener('click', function () {
      var dir = $('#saveDirInput').value.trim();
      state.saveDir = dir;
      saveSettings();
      // 告诉宿主，让它把目录持久化到 %AppData%\CtsStudio\settings.json
      send({ type: 'setSaveDir', value: dir });
      log('INFO', '存档目录已更新为：' + dir);
      toast('已保存', 'ok');
    });

    $('#saveDirInput').addEventListener('change', function (e) {
      state.saveDir = e.target.value.trim();
      saveSettings();
      send({ type: 'setSaveDir', value: state.saveDir });
    });

    $$('#themeSeg .segment').forEach(function (b) {
      b.addEventListener('click', function () {
        var t = b.getAttribute('data-theme-value');
        applyTheme(t);
        saveSettings();
        log('INFO', '主题切换为：' + t);
      });
    });

    $('#detectGame').addEventListener('change', function (e) {
      state.settings.detectGame = e.target.checked;
      saveSettings();
      log('INFO', '游戏进程检测：' + (e.target.checked ? '开启' : '关闭'));
    });

    $('#autoLoad').addEventListener('change', function (e) {
      state.settings.autoLoad = e.target.checked;
      saveSettings();
    });

    /* —— 快捷键：Ctrl+1..7 切换视图 —— */
    document.addEventListener('keydown', function (e) {
      if (!e.ctrlKey) return;
      // 概览 / 道具 / 计时器已从界面摘除，快捷键改按新的侧栏顺序排
      var map = {
        '1': 'functions', '2': 'agent', '3': 'logs', '4': 'news', '5': 'settings'
      };   // 与侧栏顺序一致：函数(2 落到自动点击) / 日志 / 更新 / 设置
      var target = map[e.key];
      if (target && VIEW_META[target]) {
        e.preventDefault();
        switchView(target);
      }
    });
  }

  function setRate(rate) {
    rate = Math.max(1, Math.min(50, rate || 10));
    state.agent.rate = rate;
    send({ type: 'agent', command: 'setRate', value: rate });
    log('INFO', '设置速率：' + rate + ' 次/秒');
    renderAgent();
    renderConnUI();
  }

  /* ========================================================================
     十二、预览模式（无宿主时的模拟行为）
     ====================================================================== */

  var previewTimer = null;

  function previewAgentToggle(run) {
    state.agent.running = run;
    state.connected = true;
    state.agent.connected = true;
    renderAgent();
    renderConnUI();

    if (previewTimer) { clearInterval(previewTimer); previewTimer = null; }

    if (run) {
      log('INFO', '（预览）自动点击已开启，这里只演示数据变化。');
      previewTimer = setInterval(function () {
        var a = state.agent;
        if (!a.running) return;
        // 粗略模拟：每次 tick 约进账 rate 次点击
        a.tapCount += a.rate;
        a.verifiedTaps += Math.max(0, a.rate - 1);
        a.lastRate = a.rate;
        renderAgent();
      }, 1000);
    } else {
      log('INFO', '[预览] 代理已停止');
    }
  }

  function enterPreviewMode() {
    IS_PREVIEW = true;   // 双保险

    var badge = $('#previewBadge');
    if (badge) badge.hidden = false;
    document.title = 'CTS AutoScript（预览模式）';

    log('WARN', '当前是浏览器预览：界面用的是示例数据，操作不会作用到游戏。');
    log('INFO', '要看真实数据，请打开 CTS AutoScript 桌面程序。');

    var mock = window.CTS_MOCK;
    if (!mock) {
      log('ERROR', 'mock.js 未能加载，预览模式无数据可用。');
      toast('mock.js 加载失败，无法预览', 'error');
      return;
    }

    state.saveDir = mock.saveDir;
    state.settings.detectGame = true;

    // 预览也给一份软件信息与前置状态，界面不会留空
    if (mock.appInfo) applyAppInfo(mock.appInfo);
    if (mock.prereqStatus) applyPrereqStatus(mock.prereqStatus);

    // 载入示例存档
    applySaveLoaded({ type: 'saveLoaded', path: mock.save.path, data: mock.save });

    applyAgentStatus(mock.agentStatus);

    (mock.logs || []).forEach(function (l) {
      log(l.level, l.message, l.time, !!l.detail);
    });

    log('INFO', '预览数据就绪：' + mock.save.items.length + ' 个道具条目、' +
        mock.save.timers.length + ' 个计时器。');

    renderSettings();
  }

  /* ========================================================================
     十三、启动
     ====================================================================== */

  function boot() {
    loadSettings();
    loadPinned();                 // 侧栏哪些函数被固定过（第一轮 status 之前生效）
    initTooltips();
    bindEvents();

    if (host) {
      host.addEventListener('message', onHostMessage);
      state.connected = false;
      log('INFO', 'CTS AutoScript 前端已就绪，等待宿主连接…');
      // 页面加载完成，通知宿主
      send({ type: 'ready' });
      // 请求一次状态，宿主不在自动推送时也能尽快同步
      setTimeout(function () { send({ type: 'agent', command: 'refreshStatus' }); }, 300);
    } else {
      enterPreviewMode();
    }

    renderOverview();
    renderItems();
    renderTimers();
    renderAgent();
    renderSettings();
    initAutoView();
    initGardenView();
    initFnHomeView();

    // 更新页 / 前置状态 / 日志档位的初始渲染
    renderAppInfo();
    renderPrereqStatus();
    renderUpdateText();
    renderChangelog();
    updateLogVisibility();

    switchView('agent');        // 概览已摘除，默认落在第一个函数页

    // 计时器每秒刷新
    setInterval(function () {
      if (state.view === 'timers') tickTimers();
    }, 1000);

    // 代理状态：停留在该页时定期刷新（自动奖励页也需要，否则状态不更新）
    setInterval(function () {
      if (host && (isFunctionView(state.view) || state.view === 'stats')) {
        send({ type: 'agent', command: 'refreshStatus' });
      }
    }, 5000);

    // 日志视图每次进入时滚到底部
    $$('.nav-item').forEach(function (btn) {
      btn.addEventListener('click', function () {
        if (btn.getAttribute('data-view') === 'logs' && state.logAutoScroll) {
          var v = $('#logView');
          if (v) v.scrollTop = v.scrollHeight;
        }
      });
    });

    // 窗口尺寸变化（宿主被拖拽/缩放）时重新上报元素坐标：
    // 外部测试脚本因此永远拿到「当前真实布局」的坐标，不会因窗口变化而点错位置。
    window.addEventListener('resize', function () { scheduleProbe('resize'); });
    window.addEventListener('orientationchange', function () { scheduleProbe('orientation'); });

    // 首屏稳定后再报一次（等字体与布局落定），避免拿到中间态矩形
    setTimeout(function () { reportProbe('boot'); }, 400);
  }

  /* 对外暴露：宿主可用 ExecuteScriptAsync 调用 CTS_STUDIO.receive(json) 兜底投递 */
  window.CTS_STUDIO = {
    receive: function (data) {
      var msg = normalizeHostData(data);
      if (msg) handleHostMessage(msg);
    },
    state: state,
    isPreview: function () { return IS_PREVIEW; }
  };

  if (document.readyState === 'loading') {
    document.addEventListener('DOMContentLoaded', boot);
  } else {
    boot();
  }
})();
