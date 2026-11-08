/* ============================================================================
   CTS AutoScript — Mock 数据
   ----------------------------------------------------------------------------
   仅在没有 WebView2 宿主时使用（例如直接用浏览器打开 index.html 预览）。
   app.js 检测到 window.chrome.webview 不存在时会自动读取本文件的 CTS_MOCK，
   进入「预览模式」，从而在离线状态下也能看到完整界面。

   数据结构与宿主真实发送的 saveLoaded / agentStatus 完全一致，
   便于前端逻辑复用同一条渲染路径。
   ========================================================================== */

(function () {
  'use strict';

  /* ---------------------------------------------------------- 工具函数 */

  // 确定性伪随机（线性同余），保证每次预览生成的数据一致，便于比对界面
  function makeRng(seed) {
    let s = seed >>> 0;
    return function () {
      s = (s * 1664525 + 1013904223) >>> 0;
      return s / 4294967296;
    };
  }

  // 生成 BigDouble 风格的大数字符串，如 "9.63e43"
  function bigDouble(rng, maxExp) {
    const mant = (rng() * 8.99 + 1).toFixed(2);      // 1.00 ~ 9.99
    const exp = Math.floor(rng() * maxExp);
    return mant + 'e' + exp;
  }

  /* ------------------------------------------------- 生成一份道具列表 */
  // 真实存档里 items 是各 group 扁平化后的数组，总数 2500+。
  // 这里按各分类的真实量级造数据，用于验证表格分页/排序性能。
  const GROUP_PLAN = [
    { group: 'mainItems',   n: 620,  maxExp: 120 },
    { group: 'dinoItems',   n: 480,  maxExp: 90  },
    { group: 'beyondItems', n: 540,  maxExp: 150 },
    { group: 'eventItems',  n: 430,  maxExp: 70  },
    { group: 'metaVars',    n: 180,  maxExp: 60  },
    { group: 'stateVars',   n: 260,  maxExp: 30  },
    { group: 'customVars',  n: 100,  maxExp: 20  }
  ];

  const ITEM_PREFIX = {
    mainItems:   ['Entropy', 'DNA', 'Idea', 'Fossil', 'Membrane', 'Nucleus', 'Cell', 'Algae'],
    dinoItems:   ['Trex', 'Raptor', 'Tricera', 'Stego', 'Brachio', 'Ptero', 'Ankylo'],
    beyondItems: ['Stardust', 'Galaxy', 'Nebula', 'Quasar', 'DarkMatter', 'Warp'],
    eventItems:  ['Event_Egg', 'Event_Feast', 'Event_Snow', 'Event_Pumpkin'],
    metaVars:    ['Meta_Prestige', 'Meta_Boost', 'Meta_Slot', 'Meta_Darwin'],
    stateVars:   ['State_Tutorial', 'State_Unlock', 'State_Flag', 'State_Phase'],
    customVars:  ['Custom_kGuid', 'Custom_LastSave', 'Custom_Device']
  };

  // 生成一份存档
  function buildItems(seed) {
    const rng = makeRng(seed);
    const items = [];
    GROUP_PLAN.forEach(function (plan) {
      const prefixes = ITEM_PREFIX[plan.group] || ['Item'];
      for (let i = 0; i < plan.n; i++) {
        const prefix = prefixes[i % prefixes.length];
        const id = prefix + '_' + String(i).padStart(4, '0');
        // 约 62% 的道具已解锁，其余为未解锁
        const ownedFlag = rng() < 0.62;
        const owned = ownedFlag ? bigDouble(rng, plan.maxExp) : '0';
        items.push({
          group: plan.group,
          id: id,
          owned: owned,
          ownedExponent: ownedFlag ? Math.floor(rng() * plan.maxExp) : 0,
          progress: +rng().toFixed(4),
          automationLevel: Math.floor(rng() * 4),
          dVar1: +(rng() * 10).toFixed(2)
        });
      }
    });
    return items;
  }

  // 计时器：startTime 是 .NET ticks 量级的大整数，duration 为纳秒量级的时长
  // 注意：必须补上 .NET 纪元偏移（0001-01-01 起算），否则前端会把 startTime
  // 当成未来的时间戳，全部判成「基准未知」。
  const DOTNET_EPOCH_TICKS = 621355968000000000;
  function buildTimers(seed) {
    const rng = makeRng(seed + 777);
    const now = Date.now() * 10000 + DOTNET_EPOCH_TICKS;   // 毫秒 → .NET ticks
    const names = ['CardStore', 'DailyReward', 'EventTimer', 'BoostTimer', 'AdTimer',
                   'ResearchTimer', 'DinoHatchery', 'PrestigeCooldown', 'MeteorShower'];
    return names.map(function (name, i) {
      const duration = Math.floor((300 + rng() * 7200) * 1e7);   // 5 分钟 ~ 2 小时（纳秒级 ticks）
      // 一部分计时器已到期（startTime 推得足够早），一部分仍在倒数
      const elapsed = duration * (i % 3 === 0 ? rng() * 1.6 : rng() * 0.8);
      return {
        id: name,
        startTime: Math.floor(now - elapsed),
        duration: duration
      };
    });
  }

  /* --------------------------------------------------------- 构造一份存档 */

  const itemsA = buildItems(20240517);

  const saveA = {
    path: 'C:\\Users\\User\\AppData\\LocalLow\\ComputerLunch\\CellToSingularity\\savedGame.txt',
    size: 2847361,
    mtime: '2026-10-09 21:14:33',
    sha1: 'a3f91c47b2e05d6c8814f7ba9e2d3c1047865afe',
    counts: {
      metaVars: 180, customVars: 100, mainItems: 620, dinoItems: 480,
      beyondItems: 540, eventItems: 430, timers: 9, stateVars: 260,
      mainRanks: 24, dinoRanks: 18, beyondRanks: 21, eventRanks: 12
    },
    bank: {
      evo: '9.63e43', idea: '1.27e31', stardust: '4.08e28',
      energy: '3.15e19', dark: '7.42e22'
    },
    items: itemsA,
    timers: buildTimers(20240517),
    custom: [
      { key: 'kGuid', value: '8f2a41c9-7d3b-4e56-9a01-bc72de5f4310' },
      { key: 'kLastSaveFile', value: 'savedGame.txt' },
      { key: 'kDeviceModel', value: 'Windows Desktop' },
      { key: 'kPlayTimeSeconds', value: '1043820' }
    ]
  };

  /* ------------------------------------------------------- 代理状态与日志 */

  const agentStatus = {
    connected: true,
    running: true,
    rate: 10,
    respectLimit: true,
    tapCount: 128734,
    verifiedTaps: 128102,
    notReadySkips: 412,
    limitSkips: 220,
    failCount: 3,
    lastError: '',
    lastRate: 9,
    /* 旧版字段：前端已改为只读展示货币，不再消费这一项（宿主仍会下发，保留以贴近真实契约） */
    tapTargets: 'evo,idea',
    simType: 'main',
    simSkips: 0,
    bankALog10: '1.66e166',
    /* ---- 货币口径（后端契约，小驼峰）：宿主下发的显示名 / 适用表 / 货币数量 ---- */
    currencyNames: 'evo=熵,idea=想法,sci=突变,dino=化石',
    currencyApplicable: 'evo,idea',
    currencyCount: 2,
    /* 活动场景示例（演示用，不要启用）：货币名与适用表都跟随活动自己的游戏数据
       currencyNames: 'evo=星尘,idea=能量,sci=暗物质,dino=—',
       currencyApplicable: 'evo,idea,sci',
       currencyCount: 3 */
    /* ---- 货币存量（后端契约：分号分隔，每段「中文名 空格 数量级」，宿主已按当前模拟过滤） ---- */
    banks: '熵 1.61e168;想法 2.57e152',
    logits: 719,
    /* ---- 函数页契约：functions[] 按 id 取用（前端不依赖数组下标） ---- */
    functions: [
      { id: 'autoTap',        name: '自动点击',             on: true,  state: '运行中 · 10 次/秒', detail: '已点击 128734 次' },
      { id: 'autoReward',     name: '自动领奖励',           on: true,  state: '已开启 · 加速 + 续满 + 离线', detail: '免费优先，其次广告' },
      { id: 'autoNanobot',    name: '自动机器人',           on: false, state: '等待补充', detail: '剩余次数 3 · 冷却剩余 12 分' },
      { id: 'autoBuyUpgrade', name: '购买 · 进化技术', on: true,  state: '运行中', detail: '已买 42 项' },
      { id: 'autoBuyGarden',  name: '购买 · 生命文明', on: false, state: '已停止', detail: '已买 18 项' },
      { id: 'autoReboot',     name: '自动重启',             on: false, state: '已停止', detail: '已重启 0 次' },
      { id: 'autoPredict',    name: '预测矩阵',         on: false, state: '已关闭', detail: '目标 熵增研究 · Lv3/10' },
      { id: 'autoEventPush',  name: '活动推图',         on: false, state: '已关闭', detail: '已买 17 / 43' }
    ],
    /* ---- 子参数（旧字段，函数页的子行仍读这些） ---- */
    autoBoost: 1,
    autoOffline: 1,
    autoNanobot: 0,
    nanobotEnabled: false,
    nanobotRecharge: 'auto',
    nanobotCharges: 3,
    nanobotNeedsRecharge: true,
    nanobotCooldown: '12 分',
    boostFillUp: true,
    boostState: 'active',
    boostMinutesLeft: 62,
    boostMaxMinutes: 240,
    freeBoostAvailable: true,
    hasPass: true,
    darwinium: 4200,
    autoUpgrade: true,
    autoGarden: false,
    upgradeBought: 42,
    gardenBought: 18,
    gardenAutoOrder: false,
    gardenOrderMode: "manual",
    upgradeInterval: 1,
    gardenAmount: 0,
    gardenInterval: 1,
    /* ---- 列表同步（自动巡检 / 上次同步结果） ---- */
    garden_sync_auto: true,
    garden_sync_last: "",
    garden_sync_added: 0,
    garden_sync_removed: 0,
    garden_sync_total: 0,
    garden_sync_reason: "尚未同步",
    /* ---- 自动重启（飞升罐进度 / 现实升级币 / 买序来源） ---- */
    rebootReady: false,
    rebootFills: 0,
    rebootFillsNeeded: 2,
    rebootEntrobits: 0,
    rebootIdeabits: 0,
    rebootCount: 0,
    realityBought: 0,
    rebootOrderSource: "none",
    autoReboot: false,
    rebootAutoBuy: true,
    rebootMode: "auto",
    rebootTimeMinutes: 60,
    rebootTimeLeftSeconds: -1,
    rebootFillsTarget: 0,
    /* ---- 预测矩阵（Prediction Matrix 自动研究 / 满级自动升级） ---- */
    predict_auto: false,
    predict_linked: true,
    predict_unit: '熵增研究',
    predict_level: 3,
    predict_max: 10,
    predict_promote_ready: false,
    predict_progress: 0.42,
    predict_upgrades: 12,
    predict_holders: 4,
    predict_speed: 1.35,
    /* ---- 活动推图（买完当前模拟所有节点的规划结果，只读展示） ---- */
    eventPush: false,
    eventPushState: '已关闭',
    eventPushPlan: '攒钱等升级 tech_x',
    eventPushRemaining: '2 小时 3 分',
    eventPushEta: '21:14',
    eventPushBought: 17,
    eventPushTotal: 43,
    eventPushLocked: 138,
    eventPushSimLeft: '非活动场景',
    eventPushInSim: false,
    dryRun: true
  };

  // detail:true 的行只在日志页切到「详细」档时显示
  const logs = [
    { level: 'INFO',  message: 'CTS AutoScript 预览模式已启动（未检测到 WebView2 宿主）', time: '21:14:30' },
    { level: 'INFO',  message: '已载入示例存档：savedGame.txt（2847361 字节）', time: '21:14:31' },
    { level: 'INFO',  message: '解析完成：mainItems 620 / dinoItems 480 / beyondItems 540', time: '21:14:31', detail: true },
    { level: 'WARN',  message: '条目 Custom_LastSave 的 owned 为字符串类型，已按大数容错解析', time: '21:14:32', detail: true },
    { level: 'INFO',  message: '代理状态刷新：running=true rate=10 tapCount=128734', time: '21:14:33', detail: true },
    { level: 'ERROR', message: '单次点击失败：目标进程未就绪（game not ready），已跳过 1 次', time: '21:14:35' },
    { level: 'WARN',  message: '触发游戏限流，本秒跳过 3 次点击', time: '21:14:36', detail: true },
    { level: 'INFO',  message: '入账确认 128102 次，实测速率 9 次/秒', time: '21:14:37' }
  ];

  /* ------------------------------------------- 软件信息 / 前置组件 / 更新 */

  // 宿主 appInfo 的同款结构
  const appInfo = {
    type: 'appInfo',
    name: 'CTS AutoScript',
    version: '1.0.0',
    subtitle: 'Cell to Singularity 自动化工具箱'
  };

  // 宿主 prereqStatus 的同款结构（预览里当作已装好）
  const prereqStatus = {
    type: 'prereqStatus',
    gameDir: 'D:\\Steam\\steamapps\\common\\Cell to Singularity',
    bepinex: true,
    plugin: true,
    webview2: true,
    agentVersion: '1.0.0',
    message: ''
  };

  // 宿主 updateResult 的同款结构：预览里演示「已是最新」
  const updateResult = {
    type: 'updateResult',
    state: 'latest',
    current: '1.0.0',
    latest: '1.0.0',
    url: '',
    message: '已经是最新版本。'
  };

  /* --------------------------------------------------------------- 导出 */

  window.CTS_MOCK = {
    version: '1.0.0',
    host: '预览模式 · Mock 数据',
    saveDir: 'C:\\Users\\User\\AppData\\LocalLow\\ComputerLunch\\CellToSingularity',
    save: saveA,
    agentStatus: agentStatus,
    logs: logs,
    appInfo: appInfo,
    prereqStatus: prereqStatus,
    updateResult: updateResult,

    // 供 app.js 在预览模式下模拟「浏览…」：直接返回预设路径
    pickPath: function () {
      return saveA.path;
    }
  };
})();
