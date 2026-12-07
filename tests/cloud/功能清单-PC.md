# PC 端（Win）功能清单（机械提取，2026-12-03）

来源：`src/TaoLive.Win/MainWindow.xaml.cs`（552 行壳）、`src/TaoLive.Kernel.Win/MediaFoundationKernel.cs`（220 行内核）grep 实证。PC 端对账表比手机/电视多一张「原型样式账」（黑底框线原型=设计锚，file-46d95e6e6878464c85b9a2c4 v7）。

## 一、交互入口（MainWindow.xaml.cs）
- W01 频道列表单击选台：OnChannelClicked（ItemClick）
- W02 备源单击切换：OnSourceClicked（_sourceItems 索引定位）
- W03 搜索框按键：OnSearchKeyDown
- W04 全局按键：OnRootKeyDown——频道号直达（数字键 MapToChar → FeedDigit）+ 帮助键（HandleDigitOrHelp）
- W05 功能按钮 Click：两处 async/同步按钮（117/177 行）

## 二、播放内核（MediaFoundationKernel : KernelBase, IPlayerKernel）
- W06 加载播放：LoadCoreAsync（url+headers）
- W07 播放/暂停/停止：PlayAsync/PauseAsync/StopAsync
- W08 状态与缓冲：GetStateAsync/GetBufferStatsAsync
- W09 缓冲配置：SetBufferConfigAsync
- W10 渲染：MediaPlayerElement 交换链，无需句柄挂面（AttachSurfaceAsync 空实现）
- W11 音轨/字幕：直播场景暂无诉求（SetTrackAsync 空实现，挂账项）

## 三、云测现状（缺口，如实挂账）
- W12 云测工作流：**零**——仓库仅有 phone-test/tv-test/source-probe，无 win-test；WinUI3/WindowsAppSDK 需 Windows runner，现有 ubuntu 云测跑不了
- W13 单元测试：tests/TaoLive.Tests 不引用 Kernel.Win/TaoLive.Win，105 项全测不覆盖 PC 端
- W14 工程挂载：TaoLive.Kernel.Win + TaoLive.Win 均已在 TaoLiveNext.sln（12-02「未挂 sln」遗留已解决）
- W15 内核公开面：IPlayerKernel 全套已实现（Load/Play/Pause/Stop/State/Buffer/BufferConfig），待核验项=真机 MF 解码实测
