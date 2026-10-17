/* ============================================================================
   CTS Studio — 前端逻辑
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
    view: 'overview',
    connected: false,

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
      // 自动点击的目标货币（多选，逗号分隔，如 "evo,idea"；可选 evo / idea / sci / dino）
      tapTargets: 'evo',
      // 当前仿真类型：main / dino / beyond / event / invalid / ''（未知）
      simType: '',
      // 因所选目标全部不适用当前仿真而跳过的次数
      simSkips: 0,
      bankALog10: '',
      // 各目标货币量级，形如 "evo:1.61e168,idea:2.57e152"（多选时逐个显示用）
      bankLog10: ''
    },

    // 计时器
    timers: [],

    // 日志
    logs: [],
    logAutoScroll: true,

    // 设置
    // 默认 light：Claude 风格本身就是暖白浅色，跟随系统在深色 Windows 上会变黑底，
    // 与设计语言相冲。用户仍可在设置里切「跟随系统 / 深色」。
    settings: { theme: 'light', detectGame: true, autoLoad: true }
  };

  /** 点击目标货币 → 中文名（槽位随事件场景互换，故标签只写货币名） */
  var TARGET_LABEL = {
    evo: '熵 / 星尘', idea: '理念 / 能量', sci: '突变 / 物质', dino: '化石 / 感知'
  };
  /** 点击目标 → 状态栏里显示的「当前量级」前缀 */
  var TARGET_BANK_LABEL = {
    evo: 'EVO', idea: 'IDEA', sci: 'SCI', dino: 'DINO'
  };
  var TARGET_KEYS = ['evo', 'idea', 'sci', 'dino'];

  /** 仿真类型 → 中文名（与代理侧 DescribeSim 一致） */
  var SIM_LABEL = {
    main: '主进化', dino: '恐龙', beyond: '超越', event: '事件', invalid: '未知'
  };

  /**
   * 货币适用范围（与代理侧 TargetAppliesToSim 一致）。
   * 依据游戏 Calculator.UpdateStat()：主进化用 a/b；恐龙用 f/e；超越用 a/e/b；事件用 a/b。
   */
  var TARGET_SIMS = {
    evo:  { main: true,  dino: false, beyond: true,  event: true  },
    idea: { main: true,  dino: false, beyond: true,  event: true  },
    sci:  { main: false, dino: true,  beyond: true,  event: false },
    dino: { main: false, dino: true,  beyond: false, event: false }
  };

  /** 该货币是否适用于当前仿真（仿真未知时一律视为适用，避免误灰） */
  function targetApplies(target) {
    var sim = state.agent.simType;
    if (!sim || sim === 'invalid') return true;
    var row = TARGET_SIMS[target];
    if (!row) return true;
    return row[sim] === true;
  }

  /** 把代理回报的逗号分隔串拆成合法 key 数组（去重、保序、未知值丢弃） */
  function parseTargets(raw) {
    var parts = String(raw === undefined || raw === null ? '' : raw).toLowerCase().split(/[,;|\s]+/);
    var out = [];
    for (var i = 0; i < parts.length; i++) {
      var p = parts[i];
      if (TARGET_KEYS.indexOf(p) >= 0 && out.indexOf(p) < 0) out.push(p);
    }
    return out;
  }

  /** 选中集合 → 发送给代理的字符串（按固定顺序，保证比较稳定） */
  function joinTargets(list) {
    var set = list || [];
    var out = [];
    TARGET_KEYS.forEach(function (k) { if (set.indexOf(k) >= 0) out.push(k); });
    return out.join(',');
  }

  /** 把代理回报的多选串归一化；空集回落到 evo（与代理侧 NormalizeTapTargets 一致） */
  function normalizeTargets(raw) {
    var list = parseTargets(raw);
    return list.length ? joinTargets(list) : 'evo';
  }

  /**
   * 解析代理回报的各目标量级串 "evo:1.61e168,idea:2.57e152" → {evo:'1.61e168', ...}
   * 单值（旧版代理只发 bankALog10）时由调用方兜底，这里只处理映射形式。
   */
  function parseBankMap(raw) {
    var out = {};
    var s = String(raw === undefined || raw === null ? '' : raw);
    if (!s) return out;
    s.split(',').forEach(function (pair) {
      var i = pair.indexOf(':');
      if (i <= 0) return;
      var k = pair.slice(0, i).trim().toLowerCase();
      var v = pair.slice(i + 1).trim();
      if (TARGET_KEYS.indexOf(k) >= 0 && v) out[k] = v;
    });
    return out;
  }

  /** 简写：querySelector */
  function $(sel, root) { return (root || document).querySelector(sel); }
  /** 简写：querySelectorAll → 真数组 */
  function $$(sel, root) { return Array.prototype.slice.call((root || document).querySelectorAll(sel)); }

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
      // 预览模式：不报错，仅记录，方便调试协议
      log('INFO', '[预览] 模拟发送 → ' + json);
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
    '.nav-item[data-view]', '.nav-sub-item[data-view]', '[data-target]', '[data-rate]', '[data-sort]',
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

    var attrs = ['data-view', 'data-target', 'data-rate', 'data-sort', 'data-theme-value',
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
      case 'log':          log(msg.level || 'INFO', msg.message || '', msg.time); break;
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

  function log(level, message, time) {
    level = (level || 'INFO').toUpperCase();
    if (['INFO', 'WARN', 'ERROR'].indexOf(level) < 0) level = 'INFO';
    state.logs.push({ level: level, message: String(message), time: time || nowTime() });
    if (state.logs.length > LOG_LIMIT) state.logs.splice(0, state.logs.length - LOG_LIMIT);
    appendLogLine(state.logs[state.logs.length - 1]);
    updateLogCount();
  }

  function appendLogLine(entry) {
    var view = $('#logView');
    if (!view) return;
    var empty = $('.log-empty', view);
    if (empty) empty.remove();

    var line = document.createElement('div');
    line.className = 'log-line log-' + entry.level;
    line.innerHTML =
      '<span class="log-time">' + esc(entry.time) + '</span>' +
      '<span class="log-level">' + esc(entry.level) + '</span>' +
      '<span class="log-msg">' + esc(entry.message) + '</span>';
    view.appendChild(line);

    // 控制 DOM 节点数量
    while (view.childElementCount > LOG_LIMIT) view.removeChild(view.firstElementChild);

    if (state.logAutoScroll) view.scrollTop = view.scrollHeight;
  }

  function updateLogCount() {
    var el = $('#logCount');
    if (el) el.textContent = formatInt(state.logs.length) + ' 条';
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
    functions: { title: '函数',   sub: '游戏内的自动化工具集合' },
    agent:     { title: '自动点击', sub: '控制游戏内代理插件' },
    auto:      { title: '自动奖励', sub: '自动续加速 · 补机器人 · 领离线奖励 · 自动购买' },
    garden:    { title: '生命 / 文明', sub: '逐项设置要买哪些生命与文明、数量、上限与次序' },
    logs:      { title: '日志',   sub: '宿主与运行时的诊断输出' },
    settings:  { title: '设置',   sub: '存档位置、外观与游戏集成' }
  };

  /** 一级标签 → 它的次级标签列表（「函数」下面挂着自动点击等工具） */
  var VIEW_SUB = {
    functions: ['agent', 'auto', 'garden']
  };

  /** 当前视图属于哪个一级标签（次级视图要把它的一级标签点亮） */
  function parentNavOf(name) {
    var keys = Object.keys(VIEW_SUB);
    for (var i = 0; i < keys.length; i++) {
      if (VIEW_SUB[keys[i]].indexOf(name) >= 0) return keys[i];
    }
    return name;
  }

  /** 一级标签若只作为分组（自己没内容页），落到它的第一个次级标签 */
  function resolveView(name) {
    var subs = VIEW_SUB[name];
    return (subs && subs.length) ? subs[0] : name;
  }


  /* ========================================================================
     自动奖励 / 自动购买
     ====================================================================== */

  /** 三种奖励的当前模式（0=关，1..4 与游戏侧一致） */
  var autoModes = { boost: 0, nanobot: 0, offline: 0 };

  /** 最近一次 agentStatus 快照，切换视图时用来回填 */
  var lastAgentStatus = null;

  function setSegment(groupId, value, attr) {
    $$(groupId + " [data-" + attr + "]").forEach(function (b) {
      var on = parseInt(b.getAttribute("data-" + attr), 10) === parseInt(value, 10);
      b.classList.toggle("is-active", on);
      b.setAttribute("aria-pressed", on ? "true" : "false");
    });
  }

  /** 把 agentStatus 里与自动奖励/购买相关的字段刷到界面 */
  function applyAutoStatus(s) {
    lastAgentStatus = s;

    var passBadge = $("#autoPassBadge");
    if (passBadge) passBadge.textContent = s.hasPass ? "通行证 有效" : "通行证 无";

    var bs = $("#boostStateText");
    if (bs) {
      if (s.boostState === "active") {
        bs.textContent = "加速中 · 剩余 " + Math.round(s.boostMinutesLeft) + " 分钟";
      } else if (s.boostState === "expired") {
        bs.textContent = s.freeBoostAvailable ? "已过期 · 免费可用" : "已过期 · 免费已用";
      } else {
        bs.textContent = "加速状态未知";
      }
    }

    var ns = $("#nanoStateText");
    if (ns) {
      // nanobotCharges 可能缺失（旧版代理尚未提供该字段），不能直接拼接 undefined
      var charges = (s.nanobotCharges === undefined || s.nanobotCharges === null)
        ? null : Number(s.nanobotCharges);
      if (charges === null) {
        ns.textContent = "机器人状态未知";
      } else {
        ns.textContent = (s.nanobotNeedsRecharge ? "需要补充" : "运行中") +
                         " · 剩 " + charges + " 次";
      }
    }

    var dn = $("#darwinNow");
    if (dn) {
      dn.textContent = (s.darwinium === undefined || s.darwinium === null)
        ? "—" : formatInt(s.darwinium);
    }

    var la = $("#lastAutoAction");
    if (la) la.textContent = s.lastAutoAction || "—";

    var st = $("#buyStats");
    if (st) {
      st.textContent = "升级 " + formatInt(s.upgradeBought || 0) +
                      " · 生命/文明 " + formatInt(s.gardenBought || 0);
    }

    // 开关与模式回填（只在值变化时写，避免打断用户操作）
    // 开关：input 才是真实状态源；label 上的 aria-checked 供探针断言
    setSwitch("#dryRunToggle", !!s.dryRun);
    setSwitch("#autoUpgradeToggle", !!s.autoUpgrade);
    setSwitch("#autoGardenToggle", !!s.autoGarden);

    syncModes(s.autoBoost, s.autoNanobot, s.autoOffline);
  }

  function syncModes(b, n, o) {
    var mb = parseInt(b || "0", 10) || 0;
    var mn = parseInt(n || "0", 10) || 0;
    var mo = parseInt(o || "0", 10) || 0;
    if (mb !== autoModes.boost) { autoModes.boost = mb; setSegment("#autoBoostSeg", mb, "mode"); }
    if (mn !== autoModes.nanobot) { autoModes.nanobot = mn; setSegment("#autoNanobotSeg", mn, "mode"); }
    if (mo !== autoModes.offline) { autoModes.offline = mo; setSegment("#autoOfflineSeg", mo, "mode"); }
  }

  function formatInt(v) {
    var n = Number(v);
    if (!isFinite(n)) return "0";
    if (n >= 1e6) return n.toExponential(2);
    return String(Math.round(n));
  }

  /** 三种模式按钮共用的绑定 */
  function bindModeGroup(groupId, command, key) {
    $$(groupId + " [data-mode]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var mode = parseInt(btn.getAttribute("data-mode"), 10);
        autoModes[key] = mode;
        setSegment(groupId, mode, "mode");
        send({ type: "agent", command: command, value: String(mode) });
      });
    });
  }

  function initAutoView() {
    bindModeGroup("#autoBoostSeg", "setAutoBoost", "boost");
    bindModeGroup("#autoNanobotSeg", "setAutoNanobot", "nanobot");
    bindModeGroup("#autoOfflineSeg", "setAutoOffline", "offline");

    bindSwitch("#dryRunToggle", function (on) {
      send({ type: "agent", command: "setAutoDryRun", value: on ? "true" : "false" });
    });

    var floor = $("#darwinFloor");
    if (floor) {
      floor.addEventListener("change", function () {
        send({ type: "agent", command: "setDarwinFloor", value: String(parseInt(floor.value, 10) || 0) });
      });
    }

    bindSwitch("#autoUpgradeToggle", function (on) {
      send({ type: "agent", command: "setAutoUpgrade", value: on ? "true" : "false" });
    });

    bindSwitch("#autoGardenToggle", function (on) {
      send({ type: "agent", command: "setAutoGarden", value: on ? "true" : "false" });
    });

    $$("#gardenAmountSeg [data-amount]").forEach(function (btn) {
      btn.addEventListener("click", function () {
        var amt = parseInt(btn.getAttribute("data-amount"), 10);
        setSegmentAmount(amt);
        send({ type: "agent", command: "setGardenAmount", value: String(amt) });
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

  function setSegmentAmount(amt) {
    $$("#gardenAmountSeg [data-amount]").forEach(function (b) {
      var on = parseInt(b.getAttribute("data-amount"), 10) === amt;
      b.classList.toggle("is-active", on);
      b.setAttribute("aria-pressed", on ? "true" : "false");
    });
  }

  /* ========================================================================
     生命 / 文明逐项购买配置
     ====================================================================== */

  /**
   * 逐项配置的状态。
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
  function gardenSerialize() {
    var out = [];
    var keys = Object.keys(gardenState.cfg);
    for (var i = 0; i < keys.length; i++) {
      var c = gardenState.cfg[keys[i]];
      out.push('"' + keys[i] + '":{"a":' + (c.a | 0) +
               ',"c":' + (c.c | 0) +
               ',"s":' + (c.s ? 'true' : 'false') +
               ',"o":' + (c.o | 0) + '}');
    }
    return '{' + out.join(',') + '}';
  }

  function gardenIsDirty() {
    return gardenSerialize() !== gardenSerializeOf(gardenState.saved);
  }

  function gardenSerializeOf(src) {
    var keys = Object.keys(src);
    var out = [];
    for (var i = 0; i < keys.length; i++) {
      var c = src[keys[i]];
      out.push('"' + keys[i] + '":{"a":' + (c.a | 0) +
               ',"c":' + (c.c | 0) +
               ',"s":' + (c.s ? 'true' : 'false') +
               ',"o":' + (c.o | 0) + '}');
    }
    return '{' + out.join(',') + '}';
  }

  function gardenUpdateDirty() {
    var hint = $('#gardenDirtyHint');
    if (hint) hint.hidden = !gardenIsDirty();
  }

  /**
   * 拉取一页列表。通过 agent 命令 gardenList 取回，
   * 响应里的 payload 形如 "META\ttotal\tpages\tpage\tgroup\n类型\t名称\t已拥有..."。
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
    var meta = lines.shift() || '';
    var m = meta.split('\t');
    // META / total / pages / page / group
    gardenState.total = m.length > 1 ? (parseInt(m[1], 10) || 0) : 0;
    gardenState.pages = m.length > 2 ? (parseInt(m[2], 10) || 0) : 0;
    var page = m.length > 3 ? (parseInt(m[3], 10) || 0) : 0;
    if (page !== gardenState.page) gardenState.page = page;

    var rows = [];
    for (var i = 0; i < lines.length; i++) {
      var ln = lines[i];
      if (!ln) continue;
      var f = ln.split('\t');
      if (f.length < 2) continue;
      rows.push({ type: f[0], name: f[1], owned: f[2] || '0' });
    }
    gardenState.rows = rows;

    // 首次拿到某条目时，若已保存配置里有它，沿用；否则给默认值
    for (var j = 0; j < rows.length; j++) {
      var t = rows[j].type;
      if (!gardenState.cfg[t]) {
        gardenState.cfg[t] = gardenState.saved[t] ? JSON.parse(JSON.stringify(gardenState.saved[t])) : gardenDefaults();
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
      var n = Object.keys(gardenState.cfg).filter(function (k) { return gardenState.cfg[k].s; }).length;
      cnt.textContent = '共 ' + gardenState.total + ' 项 · 已选 ' + n + ' 项' +
                        (gardenState.query ? '（筛选中）' : '');
    }

    if (!rows.length) {
      if (body) {
        body.innerHTML = '<tr class="empty-row"><td colspan="6">' +
          (gardenState.total ? '没有匹配的条目' : '尚未载入或没有已解锁的条目') + '</td>';
      }
    } else if (body) {
      body.innerHTML = rows.map(function (r) {
        var c = gardenCfgFor(r.type);
        return '<tr data-garden="' + esc(r.type) + '">' +
          '<td class="g-col-check"><input type="checkbox" class="g-check" data-probe' +
              (c.s ? ' checked' : '') + ' aria-label="选择 ' + esc(r.name) + '"></td>' +
          '<td><span class="g-name" title="' + esc(r.type) + '">' + esc(r.name) + '</span>' +
              '<span class="g-type">' + esc(r.type) + '</span></td>' +
          '<td class="num">' + esc(formatNumber(r.owned)) + '</td>' +
          '<td class="num"><input type="number" class="g-input g-amount" min="0" step="1" value="' + c.a + '" data-probe></td>' +
          '<td class="num"><input type="number" class="g-input g-cap" min="0" step="1" value="' + c.c + '" data-probe></td>' +
          '<td class="num"><input type="number" class="g-input g-order" min="0" step="1" value="' + c.o + '" data-probe></td>' +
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

    // 表内输入：改完即写进内存并刷新脏标记，不立刻下发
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

    // 表头全选：作用于当前列表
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
        var json = gardenSerialize();
        gardenState.saved = JSON.parse(json);
        send({ type: 'agent', command: 'setGardenConfig', value: json });
        gardenUpdateDirty();
        toast('已应用生命 / 文明配置');
      });
    }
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
      var selected = 0;
      var keys = Object.keys(gardenState.cfg);
      for (var i = 0; i < keys.length; i++) if (gardenState.cfg[keys[i]].s) selected++;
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
          '<td><span class="g-name" title="' + esc(r.type) + '">' + esc(r.name) + '</span>' +
              '<span class="g-type">' + esc(r.type) + '</span></td>' +
          '<td class="num">' + esc(formatNumber(r.owned)) + '</td>' +
          '<td class="num"><input type="number" class="g-input g-amount" min="0" step="1" value="' + c.a + '" data-probe aria-label="数量"></td>' +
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
      v.classList.toggle('is-active', v.getAttribute('data-view') === name);
    });

    $('#viewTitle').textContent = VIEW_META[name].title;
    $('#viewSub').textContent = VIEW_META[name].sub;

    // 进入特定视图时的刷新动作
    if (name === 'agent' || name === 'auto') send({ type: 'agent', command: 'refreshStatus' });
    if (name === 'garden') loadGardenList();
    if (name === 'timers') renderTimers();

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
      pathEl.title = sv.path || '';
      $('#metaSize').textContent = formatBytes(sv.size) + (sv.size ? '（' + formatInt(sv.size) + ' 字节）' : '');
      $('#metaMtime').textContent = sv.mtime || '—';
      var sha = sv.sha1 || '';
      $('#metaSha1').textContent = sha ? sha.slice(0, 12) + '…' : '—';
      $('#metaSha1').title = sha || '';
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
    if (s.tapTargets !== undefined) a.tapTargets = normalizeTargets(s.tapTargets);
    if (s.simType !== undefined) a.simType = String(s.simType || '');
    if (s.simSkips !== undefined) a.simSkips = Number(s.simSkips) || 0;
    if (s.bankALog10 !== undefined) a.bankALog10 = String(s.bankALog10 || '');
    if (s.bankLog10 !== undefined) a.bankLog10 = String(s.bankLog10 || '');

    renderAgent();
    renderConnUI();
    applyAutoStatus(s);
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

    // 主开关
    var toggle = $('#agentToggle');
    toggle.disabled = !connected;
    toggle.setAttribute('data-state', a.running ? 'running' : 'stopped');
    $('#agentToggleLabel').textContent = a.running ? '运行中' : '已停止';

    // 左侧栏次级标签旁的快速启停按钮（与主开关同一语义）
    var quick = $('#quickToggle');
    if (quick) {
      quick.disabled = !connected;
      quick.setAttribute('data-state', a.running ? 'running' : 'stopped');
      // aria-pressed 让测试/读屏能断言「运行中」，不再只能靠图标颜色
      quick.setAttribute('aria-pressed', a.running ? 'true' : 'false');
      quick.title = !connected ? '未连接游戏，不可用'
        : (a.running ? '快速关闭自动点击' : '快速开启自动点击');
      quick.setAttribute('aria-label', quick.title);
    }
    // 次级标签上的状态点：运行中显示实心，停止显示空心
    var subDot = $('#subAgent .nav-sub-dot');
    if (subDot) {
      subDot.classList.toggle('is-running', !!a.running);
      subDot.classList.toggle('is-offline', !connected);
    }
    $('#agentSub').textContent = connected
      ? (a.running ? '正在以 ' + a.rate + ' 次/秒 点击' : '点击启动自动点击代理')
      : '未连接游戏，控件不可用';

    // 速率控件
    var slider = $('#rateSlider');
    slider.disabled = !connected;
    if (document.activeElement !== slider) slider.value = a.rate;   // 不打断正在拖动的手
    $('#rateValue').textContent = a.rate;

    $$('#presetRow .chip').forEach(function (c) {
      c.disabled = !connected;
      c.classList.toggle('is-active', Number(c.getAttribute('data-rate')) === Number(a.rate));
    });

    // 选项与单次点击
    var rl = $('#respectLimit');
    rl.disabled = !connected;
    rl.checked = a.respectLimit;
    $('#singleTap').disabled = !connected;

    // 点击目标货币（多选）：选中态 = 在 tapTargets 里；非当前仿真的货币变灰但**仍可点选**
    var selected = parseTargets(a.tapTargets);
    $$('#targetRow .chip').forEach(function (c) {
      var key = c.getAttribute('data-target');
      var on = selected.indexOf(key) >= 0;
      // 断连时才真禁用；「非当前仿真」只变灰，必须仍可点选，
      // 所以这里用 is-na 类而不是 disabled（disabled 会拦掉点击）。
      c.disabled = !connected;
      c.classList.toggle('is-active', on);
      c.classList.toggle('is-na', !targetApplies(key));
      c.setAttribute('aria-pressed', on ? 'true' : 'false');
      var tag = c.querySelector('.chip-tag');
      if (tag) tag.textContent = targetApplies(key) ? '' : '非当前仿真';
    });

    // 仿真徽标
    var simName = a.simType;
    var badge = $('#simBadge');
    if (badge) {
      badge.setAttribute('data-sim', simName || '');
      badge.textContent = '仿真 ' + (SIM_LABEL[simName] || '未知');
      badge.title = connected
        ? ('当前仿真：' + (SIM_LABEL[simName] || '未知') + '；不属于该仿真的货币会自动跳过')
        : '未连接游戏，无法读取当前仿真';
    }

    // 当前量级：多选时逐个列出各货币自己的量级（代理按目标分别上报 bankLog10）
    var bankMap = parseBankMap(a.bankLog10);
    if (!connected) {
      $('#targetBank').textContent = '—';
    } else {
      var bankParts = selected.map(function (k) {
        // 旧版代理只发单值 bankALog10，作为兜底（仅对轮转到的那个目标准确）
        var v = bankMap[k] || (selected.length === 1 ? a.bankALog10 : '');
        return TARGET_BANK_LABEL[k] + ' ' + (v || '—');
      });
      $('#targetBank').textContent = bankParts.length ? bankParts.join(' / ') : '—';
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
    $('#aboutVersion').textContent = (window.CTS_MOCK && IS_PREVIEW) ? window.CTS_MOCK.version : 'v0.1.0';
    renderConnUI();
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

    /* —— 次级标签旁的快速启停按钮 —— */
    var quick = $('#quickToggle');
    if (quick) {
      quick.addEventListener('click', function (e) {
        // 别让点击冒泡到次级标签（否则会顺带切视图）
        e.stopPropagation();
        var a = state.agent;
        if (!a.connected) return;
        var cmd = a.running ? 'stop' : 'start';
        log('INFO', '快速启停：' + cmd);
        send({ type: 'agent', command: cmd });
        if (IS_PREVIEW) previewAgentToggle(cmd === 'start');
      });
    }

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
    $('#agentToggle').addEventListener('click', function () {
      var a = state.agent;
      var cmd = a.running ? 'stop' : 'start';
      log('INFO', '代理指令：' + cmd);
      send({ type: 'agent', command: cmd });
      if (IS_PREVIEW) previewAgentToggle(cmd === 'start');
    });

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

    $('#singleTap').addEventListener('click', function () {
      send({ type: 'agent', command: 'singleTap' });
      log('INFO', '发送单次点击指令');
      if (IS_PREVIEW) previewSingleTap();
    });

    // 点击目标货币（多选）：点一下切换该货币的选中状态。
    // 注意：非当前仿真的货币也能点选（只是不会真的点击），所以这里没有 disabled 判断。
    $$('#targetRow .chip').forEach(function (chip) {
      chip.addEventListener('click', function () {
        toggleTarget(chip.getAttribute('data-target'));
      });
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
      var map = {
        '1': 'overview', '2': 'items', '3': 'timers', '4': 'functions',
        '5': 'agent', '6': 'logs', '7': 'settings'
      };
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

  function setTapTargets(list, hint) {
    var joined = normalizeTargets(joinTargets(list));
    if (joined === state.agent.tapTargets) {
      renderAgent();
      return;
    }
    state.agent.tapTargets = joined;
    send({ type: 'agent', command: 'setTapTargets', value: joined });
    var names = parseTargets(joined).map(function (k) { return TARGET_LABEL[k]; }).join('、');
    log('INFO', '设置点击目标：' + names + '（' + joined + '）' + (hint || ''));
    renderAgent();
    renderConnUI();
  }

  /** 切换单个货币的选中状态（多选）。至少要保留一个，全取消时回退到首选可用项。 */
  function toggleTarget(target) {
    if (TARGET_KEYS.indexOf(target) < 0) return;
    var list = parseTargets(state.agent.tapTargets);
    var idx = list.indexOf(target);
    var hint = '';
    if (idx >= 0) {
      if (list.length === 1) {
        // 不允许空集：代理侧会回落到 evo，前端也保持一致，避免"点了没反应"
        hint = '（至少保留一个目标）';
        toast('至少保留一个点击目标', 'warn');
        return;
      }
      list.splice(idx, 1);
    } else {
      list.push(target);
      if (!targetApplies(target)) hint = '（该货币不属于当前仿真，会自动跳过）';
    }
    setTapTargets(list, hint);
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
      log('INFO', '[预览] 代理已启动（模拟数据，不会真的点击游戏）');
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

  function previewSingleTap() {
    state.agent.tapCount++;
    state.agent.verifiedTaps++;
    state.agent.lastRate = state.agent.rate;
    renderAgent();
    log('INFO', '[预览] 单次点击已确认');
  }

  function enterPreviewMode() {
    IS_PREVIEW = true;   // 双保险

    var badge = $('#previewBadge');
    if (badge) badge.hidden = false;
    document.title = 'CTS Studio（预览模式）';

    log('WARN', '未检测到 WebView2 宿主，已切换到「预览模式」，使用 mock.js 的示例数据。');
    log('INFO', '如需真实数据，请通过 CTS Studio 桌面程序（WPF + WebView2）打开本页面。');

    var mock = window.CTS_MOCK;
    if (!mock) {
      log('ERROR', 'mock.js 未能加载，预览模式无数据可用。');
      toast('mock.js 加载失败，无法预览', 'error');
      return;
    }

    state.saveDir = mock.saveDir;
    state.settings.detectGame = true;

    // 载入示例存档
    applySaveLoaded({ type: 'saveLoaded', path: mock.save.path, data: mock.save });

    applyAgentStatus(mock.agentStatus);

    (mock.logs || []).forEach(function (l) {
      log(l.level, l.message, l.time);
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
    bindEvents();

    if (host) {
      host.addEventListener('message', onHostMessage);
      state.connected = false;
      log('INFO', 'CTS Studio 前端已就绪，等待宿主连接…');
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
    switchView('overview');

    // 计时器每秒刷新
    setInterval(function () {
      if (state.view === 'timers') tickTimers();
    }, 1000);

    // 代理状态：停留在该页时定期刷新（自动奖励页也需要，否则状态不更新）
    setInterval(function () {
      if (host && (state.view === 'agent' || state.view === 'auto')) {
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
