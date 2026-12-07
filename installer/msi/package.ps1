# 生成 TaoLive Win 端安装器：微信风格自绘单页 MSI（制度 D-1 / tao-build-pitfalls 九）。
# TaoLive Win 为自包含发布（运行时随包），安装器不联网下载任何运行时，全程离线。
# 用法: powershell -File package.ps1 -PublishDir <publish目录> -OutDir <out目录> [-WixExe <wix.exe路径>]
param(
    [Parameter(Mandatory = $true)][string]$PublishDir,
    [string]$OutDir = "out",
    [string]$WixExe = "wix"
)
$ScriptVersion = "taolive-msi-v1-1202"
Write-Host "打包脚本版本: $ScriptVersion (若日志无此行, 说明运行的是旧脚本, 请全新目录重试)"
$ErrorActionPreference = 'Stop'
$ProductVersion = "1.0.0"
$UpgradeCode = "30CD1156-4604-4338-B57E-1DB1171C5B59"
$MainExeRel = "TaoLive.Win.exe"
$publishRoot = (Resolve-Path $PublishDir).Path
if (-not (Test-Path (Join-Path $publishRoot $MainExeRel))) {
    throw "发布目录里没找到 $MainExeRel : $PublishDir"
}
$iconSource = Join-Path $PSScriptRoot "TaoLive.ico"
if (-not (Test-Path $iconSource)) { throw "安装器图标缺失: $iconSource" }

# ---- 枚举发布文件: 主程序单列组件(装后启动引用), 其余走通用枚举 ----
$allFiles = Get-ChildItem -Path $publishRoot -Recurse -File
$genericFiles = $allFiles | Where-Object { $_.FullName.Substring($publishRoot.Length).TrimStart('\') -ne $MainExeRel }
$mainExeSource = ($publishRoot + '\' + $MainExeRel).Replace('\', '/')
$script:dirId = 0
$script:dirRefs = @{}
$tree = [ordered]@{}
foreach ($f in $genericFiles) {
    $rel = $f.FullName.Substring($publishRoot.Length).TrimStart('\')
    $parts = $rel -split '\\'
    $node = $tree
    for ($i = 0; $i -lt $parts.Length - 1; $i++) {
        $seg = $parts[$i]
        if (-not $node.Contains($seg)) { $node[$seg] = [ordered]@{} }
        $node = $node[$seg]
    }
}
function Get-DirXml($node, [string]$prefix) {
    $xml = ""
    foreach ($seg in $node.Keys) {
        $script:dirId++
        $id = "SUBDIR$script:dirId"
        $childPath = if ($prefix) { "$prefix\$seg" } else { $seg }
        $script:dirRefs[$childPath] = $id
        $inner = Get-DirXml $node[$seg] $childPath
        $xml += "<Directory Id=`"$id`" Name=`"$seg`">$inner</Directory>"
    }
    return $xml
}
$dirDefs = Get-DirXml $tree ""

$components = ""
foreach ($f in $genericFiles) {
    $rel = $f.FullName.Substring($publishRoot.Length).TrimStart('\')
    $parts = $rel -split '\\'
    $parent = if ($parts.Length -gt 1) { ($parts[0..($parts.Length-2)] -join '\') } else { "" }
    $dirRef = if ($parent) { $script:dirRefs[$parent] } else { "INSTALLFOLDER" }
    $src = ($publishRoot + '\' + $rel).Replace('\', '/')
    $esc = [System.Security.SecurityElement]::Escape($src)
    $components += "<Component Directory=`"$dirRef`"><File Source=`"$esc`" /></Component>"
}

# ---- 产品 MSI: 微信风格自绘单页 (许可→默认 D:\Program Files\TaoLive→安装→装后自动启动), 快捷方式自动创建, 卸载干净 ----
$wxs = @"
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">
  <Package Codepage="936" Name="TaoLive" Manufacturer="Tao" Version="$ProductVersion"
           UpgradeCode="$UpgradeCode" Scope="perMachine" Compressed="yes">
    <MajorUpgrade Schedule="afterInstallInitialize" DowngradeErrorMessage="已安装了更新版本的 TaoLive，如需重装请先在“应用”中卸载。" AllowSameVersionUpgrades="yes" />
    <Property Id="INSTALLFOLDER" Value="D:\Program Files\TaoLive" Secure="yes" />
    <Property Id="LAUNCHONEXIT" Value="1" />
    <Icon Id="AppIcon" SourceFile="$([System.IO.Path]::GetFullPath($iconSource).Replace('\','/'))" />
    <Property Id="ARPPRODUCTICON" Value="AppIcon" />
    <!-- 装/卸/升级前先结束运行中的 TaoLive: 覆盖安装时旧进程占用文件会致安装失败 -->
    <CustomAction Id="SetKillCmd" Property="KILLCMD" Value="[SystemFolder]taskkill.exe" />
    <CustomAction Id="KillRunningApp" Property="KILLCMD"
                  ExeCommand="/f /im TaoLive.Win.exe"
                  Execute="immediate" Return="ignore" />
    <CustomAction Id="LaunchAppAfterInstall" FileRef="MainExeFile" ExeCommand=""
                  Execute="immediate" Return="asyncNoWait" Impersonate="yes" />
    <InstallExecuteSequence>
      <Custom Action="SetKillCmd" After="InstallValidate" />
      <Custom Action="KillRunningApp" After="SetKillCmd" />
      <Custom Action="LaunchAppAfterInstall" After="InstallFinalize" Condition="LAUNCHONEXIT=&quot;1&quot;" />
    </InstallExecuteSequence>
    <MediaTemplate EmbedCab="yes" />

    <UI Id="TaoLiveInstallUI">
      <TextStyle Id="DlgFont" FaceName="微软雅黑" Size="9" />
      <TextStyle Id="TitleFont" FaceName="微软雅黑" Size="13" Bold="yes" />
      <Property Id="DefaultUIFont" Value="DlgFont" />

      <Dialog Id="MainDlg" Width="440" Height="296" Title="[ProductName] 安装程序">
        <Control Id="Title" Type="Text" X="20" Y="12" Width="400" Height="22" Text="{\TitleFont}安装 TaoLive" />
        <Control Id="LicenseText" Type="Text" X="20" Y="42" Width="400" Height="92" Text="TaoLive $ProductVersion，免费使用。本软件按“现状”提供：请仅将它用于合法合规的直播播放用途，作者不对使用本软件产生的任何损失承担责任。" />
        <Control Id="AcceptCheck" Type="CheckBox" X="20" Y="140" Width="400" Height="16" Property="LICENSE_ACCEPTED" CheckBoxValue="1" Text="我已阅读并同意以上说明" />
        <Control Id="SepLine" Type="Line" X="20" Y="164" Width="400" Height="1" />
        <Control Id="DirLabel" Type="Text" X="20" Y="174" Width="400" Height="14" Text="安装目录（可直接输入，不存在的文件夹会自动创建）：" />
        <Control Id="DirEdit" Type="PathEdit" X="20" Y="192" Width="310" Height="17" Property="INSTALLFOLDER" />
        <Control Id="InstallNow" Type="PushButton" X="340" Y="236" Width="80" Height="24" Default="yes" Text="立即安装">
          <Publish Event="SpawnDialog" Value="AcceptWarnDlg" Condition="NOT LICENSE_ACCEPTED" Order="1" />
          <Publish Event="NewDialog" Value="VerifyReadyDlg" Condition="LICENSE_ACCEPTED" Order="2" />
        </Control>
        <Control Id="CancelBtn" Type="PushButton" X="340" Y="264" Width="80" Height="24" Cancel="yes" Text="取消">
          <Publish Event="EndDialog" Value="Exit" />
        </Control>
      </Dialog>

      <Dialog Id="VerifyReadyDlg" Width="440" Height="110" Title="[ProductName] 安装程序">
        <Control Id="ReadyText" Type="Text" X="20" Y="30" Width="400" Height="24" Text="准备安装 TaoLive，点击“安装”开始。运行组件已随包内置，全程离线。" />
        <Control Id="BackBtn" Type="PushButton" X="250" Y="78" Width="80" Height="24" Text="返回">
          <Publish Event="NewDialog" Value="MainDlg" />
        </Control>
        <Control Id="InstallBtn" Type="PushButton" X="340" Y="78" Width="80" Height="24" Default="yes" Text="安装">
          <Publish Event="EndDialog" Value="Return" />
        </Control>
      </Dialog>

      <Dialog Id="ProgressDlg" Width="440" Height="100" Title="[ProductName] 安装程序" Modeless="yes">
        <Control Id="ProgressText" Type="Text" X="20" Y="24" Width="400" Height="14" Text="正在安装，请稍候……" />
        <Control Id="ProgressBar" Type="ProgressBar" X="20" Y="48" Width="400" Height="14" Text="正在安装" />
        <Control Id="CancelBtn" Type="PushButton" X="340" Y="70" Width="80" Height="24" Cancel="yes" Text="取消">
          <Publish Event="SpawnDialog" Value="CancelDlg" />
        </Control>
      </Dialog>

      <Dialog Id="AcceptWarnDlg" Width="280" Height="100" Title="[ProductName] 安装程序">
        <Control Id="WarnText" Type="Text" X="20" Y="18" Width="240" Height="18" Text="请先勾选“我已阅读并同意以上说明”。" />
        <Control Id="OkBtn" Type="PushButton" X="100" Y="60" Width="80" Height="24" Default="yes" Text="确定">
          <Publish Event="EndDialog" Value="Return" />
        </Control>
      </Dialog>
      <Dialog Id="CancelDlg" Width="280" Height="100" Title="[ProductName] 安装程序">
        <Control Id="CancelText" Type="Text" X="20" Y="18" Width="240" Height="18" Text="确定要取消安装吗？" />
        <Control Id="YesBtn" Type="PushButton" X="60" Y="60" Width="80" Height="24" Default="yes" Text="是">
          <Publish Event="EndDialog" Value="Exit" />
        </Control>
        <Control Id="NoBtn" Type="PushButton" X="150" Y="60" Width="80" Height="24" Text="否">
          <Publish Event="EndDialog" Value="Return" />
        </Control>
      </Dialog>

      <Dialog Id="ExitDialog" Width="440" Height="110" Title="[ProductName] 安装程序">
        <Control Id="DoneText" Type="Text" X="20" Y="30" Width="400" Height="24" Text="TaoLive 安装完成。" />
        <Control Id="LaunchCheck" Type="CheckBox" X="20" Y="56" Width="400" Height="16" Property="LAUNCHONEXIT" CheckBoxValue="1" Text="安装完成后立即启动 TaoLive" />
        <Control Id="FinishBtn" Type="PushButton" X="340" Y="78" Width="80" Height="24" Default="yes" Text="完成">
          <Publish Event="EndDialog" Value="Return" />
        </Control>
      </Dialog>
      <Dialog Id="UserExitDlg" Width="440" Height="110" Title="[ProductName] 安装程序">
        <Control Id="UserExitText" Type="Text" X="20" Y="30" Width="400" Height="24" Text="安装已取消，本机未做任何更改。" />
        <Control Id="FinishBtn" Type="PushButton" X="340" Y="78" Width="80" Height="24" Default="yes" Text="完成">
          <Publish Event="EndDialog" Value="Return" />
        </Control>
      </Dialog>
      <Dialog Id="FatalErrorDlg" Width="440" Height="110" Title="[ProductName] 安装程序">
        <Control Id="ErrorText" Type="Text" X="20" Y="30" Width="400" Height="24" Text="安装未完成，请重试或联系开发者。" />
        <Control Id="FinishBtn" Type="PushButton" X="340" Y="78" Width="80" Height="24" Default="yes" Text="完成">
          <Publish Event="EndDialog" Value="Return" />
        </Control>
      </Dialog>

      <InstallUISequence>
        <CostFinalize Sequence="950" />
        <Show Dialog="MainDlg" Sequence="1250" />
        <Show Dialog="ProgressDlg" Before="ExecuteAction" />
        <Show Dialog="ExitDialog" OnExit="success" />
        <Show Dialog="UserExitDlg" OnExit="cancel" />
        <Show Dialog="FatalErrorDlg" OnExit="error" />
      </InstallUISequence>
    </UI>

    <StandardDirectory Id="DesktopFolder" />
    <StandardDirectory Id="ProgramFiles6432Folder">
      <Directory Id="INSTALLFOLDER" Name="TaoLive">$dirDefs</Directory>
    </StandardDirectory>
    <StandardDirectory Id="ProgramMenuFolder">
      <Directory Id="ApplicationProgramsFolder" />
    </StandardDirectory>

    <Feature Id="Core" Title="TaoLive 主程序" Description="TaoLive 播放器（必装）" Level="1" AllowAbsent="no">
      $components
      <Component Directory="INSTALLFOLDER">
        <File Id="MainExeFile" Source="$mainExeSource" KeyPath="yes" />
      </Component>
      <Component Directory="ApplicationProgramsFolder">
        <Shortcut Id="MenuLnk" Name="TaoLive" Target="[INSTALLFOLDER]TaoLive.Win.exe" WorkingDirectory="INSTALLFOLDER">
          <ShortcutProperty Key="System.AppUserModel.ID" Value="Tao.TaoLive.Win" />
        </Shortcut>
        <RemoveFolder Id="RemoveMenuDir" On="uninstall" />
        <RegistryValue Root="HKCU" Key="Software\Tao\TaoLive" Name="MenuShortcut" Type="integer" Value="1" KeyPath="yes" />
      </Component>
      <Component Directory="DesktopFolder">
        <Shortcut Id="DesktopLnk" Name="TaoLive" Target="[INSTALLFOLDER]TaoLive.Win.exe" WorkingDirectory="INSTALLFOLDER">
          <ShortcutProperty Key="System.AppUserModel.ID" Value="Tao.TaoLive.Win" />
        </Shortcut>
        <RegistryValue Root="HKCU" Key="Software\Tao\TaoLive" Name="DesktopShortcut" Type="integer" Value="1" KeyPath="yes" />
      </Component>
    </Feature>
  </Package>
</Wix>
"@

$tmpDir = if ($env:TEMP) { $env:TEMP } else { [System.IO.Path]::GetTempPath() }
$wxsPath = Join-Path $tmpDir "TaoLive.Package.wxs"
[System.IO.File]::WriteAllText($wxsPath, $wxs, (New-Object System.Text.UTF8Encoding($true)))

if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }
$outFull = (Resolve-Path $OutDir).Path

# ---- 构建 MSI ----
$msi = Join-Path $outFull "TaoLive-$ProductVersion-x64.msi"
if (Test-Path $msi) { Remove-Item $msi -Force }
Write-Host "构建产品 MSI..."
& $WixExe build $wxsPath -arch x64 -pdbtype none -o $msi 2>&1 | Tee-Object -FilePath (Join-Path $outFull "msi-build.log")
if ($LASTEXITCODE -ne 0) {
    Write-Host "打包配置已保存: $wxsPath (排错用, 请把此文件与上方完整报错一并发出)"
    throw "WiX 构建 msi 失败"
}
Write-Host "MSI 已生成: $msi"

# ---- 收尾自检: out 只允许 1 个 msi (制度九-1) ----
$msiCount = (Get-ChildItem -Path $outFull -Filter *.msi).Count
if ($msiCount -ne 1) { throw "out 目录 msi 数量=$msiCount, 制度要求唯一 msi" }
$size = (Get-Item $msi).Length
"产品 MSI:        {0:N1} MB" -f ($size/1MB) | Tee-Object -FilePath (Join-Path $outFull "pack-baseline.txt")
Write-Host "PACK_OK: $msi"
