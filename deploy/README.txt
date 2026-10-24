CTS AutoScript  —— 一键部署说明
====================================

这个压缩包已经包含运行所需的全部内容，不需要安装 .NET、Python 或任何开发工具。


一、部署（约 30 秒）
--------------------
  推荐做法：在软件里装，不用双击任何脚本。

  1. 把《从细胞到奇点》游戏完全退出（Steam 里点「停止」）。
  2. 双击  CtsStudio\CtsStudio.exe 打开软件。
  3. 进「设置」→「游戏集成」，点「一键安装前置」。
  4. 安装过程逐条显示在「日志」页，看到「全部完成」即可。

  软件会自动完成：
    - 从 Steam 库清单里找到游戏安装目录（不用手填路径）
    - 如果游戏还没装 BepInEx，自动装好 BepInEx 5.4.23.5 (x64)
    - 把 CtsAgent.dll 放进 BepInEx\plugins，并做 SHA256 校验
    - 检查 WebView2 运行时（CTS AutoScript 界面需要）

  如果软件找不到游戏目录（比如 Steam 装在非常规位置），
  可以改运行包内的 一键安装.bat 手动指定：
      一键安装.bat  -GameDir "D:\Steam\steamapps\common\Cell to Singularity"

  卸载也在软件里：「设置」→「游戏集成」→「卸载插件」；
  要连 BepInEx 一起删，点「彻底卸载（含 BepInEx）」。


二、使用
--------
  1. 先启动游戏（Steam 正常启动即可，BepInEx 会自动注入）。
  2. 双击  CtsStudio\CtsStudio.exe
  3. 界面左上角显示「已连接」即表示宿主与游戏内代理已经连上。

  自动点击默认是关闭的，需要手动点「自动点击」页里的总开关才会开始。


三、卸载
--------
  软件里：「设置」→「游戏集成」→「卸载插件」——
  只删除 CtsAgent.dll，BepInEx 本体保留（避免影响你其他的 mod）。

  要连 BepInEx 一起删除：点「彻底卸载（含 BepInEx）」，
  或运行包内的 卸载.bat -RemoveBepInEx


四、常见问题
------------
  Q: 启动脚本报「游戏正在运行」
  A: 关掉游戏再重跑。游戏开着时 dll 会被占用，且新插件不会加载。

  Q: 界面打不开 / 白屏
  A: 缺少 WebView2 运行时。安装脚本会检测并提示，
     也可从 https://developer.microsoft.com/microsoft-edge/webview2/ 下载
     Evergreen Runtime 安装。

  Q: 左上角一直显示「未连接」
  A: 说明游戏内代理没起来。检查：
     - 游戏是否通过 Steam 正常启动；
     - 游戏目录下是否有 winhttp.dll 和 BepInEx\core\BepInEx.dll；
     - BepInEx\LogOutput.log 里是否出现 CtsAgent 的加载记录。
     第一次装完 BepInEx 必须重启游戏。

  Q: 杀毒软件报警
  A: 本程序通过注入方式与游戏通信，行为特征与部分外挂相似，可能被误报。
     源码完全公开，可自行审阅后加白名单。

  Q: 会被封号吗
  A: 本工具只模拟玩家点击（调用游戏自身的点击方法），不修改存档、不修改数值。
     《从细胞到奇点》是单机游戏，但仍请自行评估风险。


五、文件说明
------------
  CtsStudio\            桌面主程序（self-contained，已内嵌 .NET 8）
  plugins\              游戏内代理插件 CtsAgent.dll
  third_party\          BepInEx 官方包（安装时释放到游戏目录）
  install.ps1           部署脚本本体（.bat 只是它的启动器）
  NOTICE.txt            第三方组件与许可声明
  LICENSE               MIT 许可


日志位置：
  游戏/BepInEx   <游戏目录>\BepInEx\LogOutput.log
  桌面程序       %APPDATA%\CtsStudio\logs\ctsstudio.log

本程序与 Computer Lunch 无关，不包含游戏本体的任何代码或资源。