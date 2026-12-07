# UIA 界面自动化探针（固定剧本回归）：附加 TaoLive.Win 进程，枚举控件树，
# 按剧本点通主入口，逐条断言落账。断言口径：每条带可失败实效断言（九.11 第六钉子）。
# 用法: pwsh -File uia-probe.ps1 -ProcName TaoLive.Win -OutDir ./uia
param(
  [string]$ProcName = 'TaoLive.Win',
  [string]$OutDir = './uia'
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

$script:fail = 0
function Assert([string]$name, [bool]$cond, [string]$detail = '') {
  $tag = if ($cond) { 'PASS' } else { $script:fail++; 'FAIL' }
  Write-Host "UIA_ASSERT $name $tag $detail"
  if (-not $cond) { Add-Content -Path "$OutDir/asserts.log" -Value "FAIL $name $detail" }
  else { Add-Content -Path "$OutDir/asserts.log" -Value "PASS $name $detail" }
}
function Snap([string]$name) {
  $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
  $bmp = New-Object System.Drawing.Bitmap($bounds.Width, $bounds.Height)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen(0, 0, 0, 0, $bmp.Size)
  $bmp.Save("$OutDir/$name")
  $g.Dispose(); $bmp.Dispose()
  Write-Host "snap: $name"
}

# 1. 等进程与窗口句柄
$proc = $null
for ($i = 0; $i -lt 60; $i++) {
  $proc = Get-Process -Name $ProcName -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
  if ($proc) { break }
  Start-Sleep -Seconds 2
}
if (-not $proc) { Write-Host 'UIA_FAIL: 进程或主窗口句柄未就绪'; exit 1 }
Start-Sleep -Seconds 5   # 等界面装配完

$root = [System.Windows.Automation.AutomationElement]::FromHandle($proc.MainWindowHandle)
if (-not $root) { Write-Host 'UIA_FAIL: AutomationElement 取根失败'; exit 1 }
Assert 'window_attached' $true ("pid=$($proc.Id) title=$($root.Current.Name)")

# 2. 全量控件树落盘（界面布局账原料）
function DumpTree($el, $depth, $maxDepth) {
  $c = $el.Current
  $o = [ordered]@{ t = $c.ControlType.ProgrammaticName; n = $c.Name; id = $c.AutomationId }
  if ($c.BoundingRectangle.Width -gt 0) { $o.rect = "$([int]$c.BoundingRectangle.X),$([int]$c.BoundingRectangle.Y),$([int]$c.BoundingRectangle.Width)x$([int]$c.BoundingRectangle.Height)" }
  if ($depth -lt $maxDepth) {
    $kids = @()
    $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
    $child = $walker.GetFirstChild($el)
    $n = 0
    while ($child -and $n -lt 400) {
      $kids += ,(DumpTree $child ($depth + 1) $maxDepth)
      $child = $walker.GetNextSibling($child); $n++
    }
    if ($kids.Count) { $o.c = $kids }
  }
  return $o
}
$tree = DumpTree $root 0 14
$tree | ConvertTo-Json -Depth 20 -Compress | Set-Content "$OutDir/uia-tree.json" -Encoding UTF8
Write-Host "tree dumped: $OutDir/uia-tree.json"

function FindBtn([string]$name) {
  $cond = New-Object System.Windows.Automation.AndCondition(
    (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)),
    (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $name)))
  return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}
function InvokeEl($el) {
  if (-not $el) { return }
  try { $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
  catch {
    # 无 InvokePattern 的元素（如 ListItem）走 SelectionItem 或点击中心点
    try { $el.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select() }
    catch {
      $r = $el.Current.BoundingRectangle
      if ($r.Width -gt 0) {
        Add-Type -MemberDefinition '[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y); [DllImport("user32.dll")] public static extern void mouse_event(uint f, uint x, uint y, uint d, int e);' -Name U -Namespace Win32
        [Win32.U]::SetCursorPos([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2))
        [Win32.U]::mouse_event(2, 0, 0, 0, 0); [Win32.U]::mouse_event(4, 0, 0, 0, 0)
      }
    }
  }
}

# 3. 固定剧本：导航栏三入口
foreach ($n in @('频道总览', '播放页', '设置')) {
  $b = FindBtn $n
  Assert "nav_$n" ($null -ne $b)
}

# 4. 打开频道总览抽屉 → 页签与频道列表
$btnOverview = FindBtn '频道总览'
if ($btnOverview) {
  InvokeEl $btnOverview
  Start-Sleep -Seconds 2
  Snap 'uia-01-overview-open.png'
  $tabNames = @('全部', '央视', '卫视', '地方', '纪录', '少儿', '收藏')
  $found = @{}
  $allBtns = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants,
    (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)))
  foreach ($b in $allBtns) {
    $n = $b.Current.Name
    # 页签带计数（PC对齐批⑦）：按前缀匹配，「全部 158」也算命中「全部」
    foreach ($t in $tabNames) { if ($n -eq $t -or $n -like "$t *") { $found[$t] = $b; break } }
  }
  Assert 'tabs_present' ($found.Count -ge 5) ("found=$($found.Keys -join ',')")

  # 点卫视页签 → 频道列表出条目
  if ($found['卫视']) {
    InvokeEl $found["卫视"]
    Start-Sleep -Seconds 2
    $listCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::List)
    $lists = $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $listCond)
    $itemCount = 0
    foreach ($l in $lists) {
      $items = $l.FindAll([System.Windows.Automation.TreeScope]::Descendants,
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
      if ($items.Count -gt $itemCount) { $itemCount = $items.Count; $script:bigList = $l }
    }
    Assert 'channel_list_populated' ($itemCount -gt 0) "items=$itemCount"

    # 点第一个频道 → 起播（NowPlayingText 有台名）
    if ($itemCount -gt 0) {
      $first = $script:bigList.FindFirst([System.Windows.Automation.TreeScope]::Descendants,
        (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)))
      if ($first) {
        $chName = $first.Current.Name
        InvokeEl $first
        Start-Sleep -Seconds 6
        Snap 'uia-02-channel-clicked.png'
        Assert 'channel_click_no_crash' ($null -ne (Get-Process -Name $ProcName -ErrorAction SilentlyContinue)) "clicked=$chName"
      }
    }
  }
  # 关抽屉回播放页
  $btnNow = FindBtn '播放页'
  if ($btnNow) { InvokeEl $btnNow; Start-Sleep -Seconds 1 }
}

# 5. 播放控制条：按钮在位 + 播放状态语义（播放中=停止）
$playBtn = $null
foreach ($n in @('停止', '暂停', '播放')) { $playBtn = FindBtn $n; if ($playBtn) { break } }
Assert 'play_button_present' ($null -ne $playBtn)
foreach ($n in @('静音 M', '收藏', '画中画 P', '全屏 F')) {
  $b = FindBtn $n
  Assert "ctrl_$n" ($null -ne $b)
}
# 静音切换实效断言：点击后文案变化（M→取消静音/静音 M 往返）
$muteBtn = FindBtn '静音 M'
if (-not $muteBtn) { $muteBtn = FindBtn '取消静音 M' }
if ($muteBtn) {
  $before = $muteBtn.Current.Name
  InvokeEl $muteBtn
  Start-Sleep -Seconds 2
  $after = $null
  foreach ($n in @('静音 M', '取消静音 M')) { $after = FindBtn $n; if ($after) { break } }
  Assert 'mute_toggle_effective' ($after -and $after.Current.Name -ne $before) "before=$before after=$($after.Current.Name)"
}
Snap 'uia-03-final.png'

# 6. 管道级实效断言（出画归因定谳）：读 KPI 水位/状态灯/首帧/连播/台名
#    水位>0s 且首帧有值 = 数据流入且解码在走，出画问题在渲染/截屏层；全 "—" = 数据未进来（风控归因成立）
Start-Sleep -Seconds 55   # 等起播与水位泵刷新
function FindText([string]$id) {
  $cond = New-Object System.Windows.Automation.AndCondition(
    (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)),
    (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)))
  $el = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
  if ($el) { return $el.Current.Name }
  # AutomationId 不可用时按树 JSON 兜底：遍历 Text 找近似
  return $null
}
$water = FindText 'KpiWater'; $first = FindText 'KpiFirstFrame'; $dur = FindText 'KpiDuration'
$now = FindText 'NowPlayingText'
Write-Host "PIPELINE KpiWater=$water KpiFirstFrame=$first KpiDuration=$dur NowPlaying=$now"
$waterSec = if ($water -match '(\d+(?:\.\d+)?)') { [double]$Matches[1] } else { -1 }
Assert 'pipeline_water_positive' ($waterSec -gt 0) "KpiWater=$water"
Assert 'pipeline_firstframe_present' ($first -and $first -ne '—') "KpiFirstFrame=$first"
Assert 'pipeline_nowplaying_set' ($now -and $now.Trim() -ne '' -and $now -ne 'TaoLive') "NowPlaying=$now"

Write-Host "UIA_DONE fail=$script:fail"
if ($script:fail -gt 0) { exit 1 } else { exit 0 }
