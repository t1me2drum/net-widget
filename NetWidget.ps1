# NetWidget - small always-on-top desktop widget for Windows 10/11.
# Shows ping to 8.8.8.8 (with a sparkline and packet loss) and current
# network download / upload speed plus session totals.
#
# Run:   NetWidget.cmd   (or: powershell -NoProfile -ExecutionPolicy Bypass -STA -File NetWidget.ps1)
# Move:  drag with the left mouse button (position is remembered)
# Pin:   pin button in the top right corner keeps it on top of all windows
# Menu:  right click (always on top, reset totals, exit)
#
# The file is kept ASCII-only so Windows PowerShell 5.1 reads it correctly.

param(
    [string]$Target = '8.8.8.8',
    [int]$IntervalMs = 1000,
    [int]$TimeoutMs = 1000
)

Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

# Make sure only one copy runs.
$mutexCreated = $false
$mutex = New-Object System.Threading.Mutex($true, 'Local\NetWidget_8888', [ref]$mutexCreated)
if (-not $mutexCreated) { exit }

# The target goes into XAML, so escape it (quotes, <, &).
$TargetXml = [System.Security.SecurityElement]::Escape($Target)

$arrowDown = [char]0x2193
$arrowUp   = [char]0x2191

[xml]$xaml = @"
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        Title="NetWidget" WindowStyle="None" AllowsTransparency="True"
        Background="Transparent" Topmost="False" ShowInTaskbar="True"
        ResizeMode="NoResize" SizeToContent="WidthAndHeight"
        FontFamily="Segoe UI Variable Text, Segoe UI" UseLayoutRounding="True">
  <Border CornerRadius="12" Background="#E6202127" BorderBrush="#30FFFFFF"
          BorderThickness="1" Padding="14,10,14,12">
    <StackPanel Width="190">
      <Grid>
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width="*"/>
          <ColumnDefinition Width="Auto"/>
          <ColumnDefinition Width="Auto"/>
        </Grid.ColumnDefinitions>
        <TextBlock Grid.Column="0" Text="PING $TargetXml" Foreground="#99FFFFFF" FontSize="11"
                   VerticalAlignment="Center"/>
        <TextBlock Grid.Column="1" x:Name="PingText" Text="..." Foreground="#FFFFFF" FontSize="20"
                   FontWeight="SemiBold" VerticalAlignment="Center"/>
        <Button Grid.Column="2" x:Name="PinBtn" Width="22" Height="22" Margin="6,0,-6,0"
                VerticalAlignment="Center" Cursor="Hand" Focusable="False">
          <Button.Template>
            <ControlTemplate TargetType="Button">
              <Border x:Name="Bd" Background="Transparent" CornerRadius="5">
                <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
              </Border>
              <ControlTemplate.Triggers>
                <Trigger Property="IsMouseOver" Value="True">
                  <Setter TargetName="Bd" Property="Background" Value="#26FFFFFF"/>
                </Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
          </Button.Template>
          <TextBlock x:Name="PinIcon" FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets"
                     FontSize="12" Text="&#xE718;" Foreground="#80FFFFFF"/>
        </Button>
      </Grid>
      <Border Height="30" Margin="0,4,0,2" Background="#14FFFFFF" CornerRadius="4"
              ClipToBounds="True">
        <Canvas x:Name="SparkCanvas">
          <Polyline x:Name="Spark" Stroke="#4ADE80" StrokeThickness="1.5"
                    StrokeLineJoin="Round"/>
        </Canvas>
      </Border>
      <Grid Margin="0,0,0,6">
        <TextBlock x:Name="LossText" Text="loss 0%" Foreground="#80FFFFFF" FontSize="10"/>
        <TextBlock x:Name="AvgText" Text="" Foreground="#80FFFFFF" FontSize="10"
                   HorizontalAlignment="Right"/>
      </Grid>
      <Grid>
        <Grid.ColumnDefinitions>
          <ColumnDefinition Width="*"/>
          <ColumnDefinition Width="*"/>
        </Grid.ColumnDefinitions>
        <StackPanel Grid.Column="0">
          <TextBlock Text="$arrowDown IN" Foreground="#60A5FA" FontSize="11" FontWeight="SemiBold"/>
          <TextBlock x:Name="DownText" Text="0 Kbps" Foreground="#FFFFFF" FontSize="15"/>
          <TextBlock x:Name="DownTotal" Text="0 MB" Foreground="#80FFFFFF" FontSize="10"/>
        </StackPanel>
        <StackPanel Grid.Column="1">
          <TextBlock Text="$arrowUp OUT" Foreground="#F472B6" FontSize="11" FontWeight="SemiBold"/>
          <TextBlock x:Name="UpText" Text="0 Kbps" Foreground="#FFFFFF" FontSize="15"/>
          <TextBlock x:Name="UpTotal" Text="0 MB" Foreground="#80FFFFFF" FontSize="10"/>
        </StackPanel>
      </Grid>
    </StackPanel>
  </Border>
  <Window.ContextMenu>
    <ContextMenu>
      <MenuItem x:Name="MenuTop" Header="Always on top" IsCheckable="True"/>
      <MenuItem x:Name="MenuReset" Header="Reset totals"/>
      <Separator/>
      <MenuItem x:Name="MenuExit" Header="Exit"/>
    </ContextMenu>
  </Window.ContextMenu>
</Window>
"@

$win = [Windows.Markup.XamlReader]::Load((New-Object System.Xml.XmlNodeReader $xaml))
$ui = @{}
foreach ($n in 'PinBtn','PinIcon','PingText','SparkCanvas','Spark','LossText','AvgText','DownText','DownTotal','UpText','UpTotal') {
    $ui[$n] = $win.FindName($n)
}
$menu = $win.ContextMenu
$menuTop   = $menu.Items | Where-Object { $_.Name -eq 'MenuTop' }
$menuReset = $menu.Items | Where-Object { $_.Name -eq 'MenuReset' }
$menuExit  = $menu.Items | Where-Object { $_.Name -eq 'MenuExit' }

$bc = New-Object System.Windows.Media.BrushConverter
$brushGood = $bc.ConvertFromString('#4ADE80')
$brushMid  = $bc.ConvertFromString('#FACC15')
$brushBad  = $bc.ConvertFromString('#F87171')
$brushText = $bc.ConvertFromString('#FFFFFF')
$brushDim  = $bc.ConvertFromString('#80FFFFFF')
$brushPin  = $bc.ConvertFromString('#FACC15')

# ---------- settings (remembered between runs) ----------
$cfgDir  = Join-Path $env:APPDATA 'NetWidget'
$cfgPath = Join-Path $cfgDir 'settings.json'
$cfg = @{ Pinned = $false; Left = $null; Top = $null }
try {
    if (Test-Path $cfgPath) {
        $j = Get-Content $cfgPath -Raw | ConvertFrom-Json
        if ($null -ne $j.Pinned) { $cfg.Pinned = [bool]$j.Pinned }
        if ($null -ne $j.Left -and $null -ne $j.Top) { $cfg.Left = [double]$j.Left; $cfg.Top = [double]$j.Top }
    }
} catch { }

function Save-Settings {
    try {
        if (-not (Test-Path $cfgDir)) { New-Item -ItemType Directory -Path $cfgDir | Out-Null }
        $cfg | ConvertTo-Json | Set-Content -Path $cfgPath -Encoding UTF8
    } catch { }
}

function Set-Pinned([bool]$on) {
    $cfg.Pinned = $on
    $win.Topmost = $on
    $menuTop.IsChecked = $on
    if ($on) {
        $ui.PinIcon.Text = [string][char]0xE840      # filled pin
        $ui.PinIcon.Foreground = $brushPin
        $ui.PinBtn.ToolTip = 'Pinned on top (click to unpin)'
    } else {
        $ui.PinIcon.Text = [string][char]0xE718      # outline pin
        $ui.PinIcon.Foreground = $brushDim
        $ui.PinBtn.ToolTip = 'Pin on top of all windows'
    }
    Save-Settings
}

# ---------- helpers ----------
function Format-Rate([double]$bytesPerSec) {
    $bits = $bytesPerSec * 8
    if ($bits -ge 1e9) { return '{0:0.00} Gbps' -f ($bits / 1e9) }
    if ($bits -ge 1e6) { return '{0:0.0} Mbps'  -f ($bits / 1e6) }
    return '{0:0} Kbps' -f ($bits / 1e3)
}

function Format-Bytes([double]$b) {
    if ($b -ge 1TB) { return '{0:0.00} TB' -f ($b / 1TB) }
    if ($b -ge 1GB) { return '{0:0.00} GB' -f ($b / 1GB) }
    if ($b -ge 1MB) { return '{0:0.0} MB'  -f ($b / 1MB) }
    return '{0:0} KB' -f ($b / 1KB)
}

$skipPattern = 'Hyper-V|VirtualBox|VMware|vEthernet|Virtual|Pseudo|Loopback|Bluetooth|TAP-|WAN Miniport'

function Get-Counters {
    $result = @{}
    foreach ($nic in [System.Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
        if ($nic.OperationalStatus -ne 'Up') { continue }
        if ($nic.NetworkInterfaceType -in 'Loopback', 'Tunnel') { continue }
        if ($nic.Description -match $skipPattern -or $nic.Name -match $skipPattern) { continue }
        try {
            $s = $nic.GetIPStatistics()
            $result[$nic.Id] = @([double]$s.BytesReceived, [double]$s.BytesSent)
        } catch { }
    }
    return $result
}

# ---------- state ----------
$state = @{
    Prev      = Get-Counters
    PrevTime  = [DateTime]::UtcNow
    TotalIn   = 0.0
    TotalOut  = 0.0
    History   = New-Object System.Collections.Generic.List[object]   # ping ms or $null for timeout
    MaxPoints = 60
    Ping      = New-Object System.Net.NetworkInformation.Ping
    Task      = $null
}

function Update-Ping {
    $t = $state.Task
    if ($t -and $t.IsCompleted) {
        $ms = $null
        if (-not $t.IsFaulted -and -not $t.IsCanceled) {
            $r = $t.Result
            if ($r.Status -eq 'Success') { $ms = [int]$r.RoundtripTime }
        }
        $state.History.Add($ms)
        while ($state.History.Count -gt $state.MaxPoints) { $state.History.RemoveAt(0) }
        $state.Task = $null

        if ($null -eq $ms) {
            $ui.PingText.Text = 'timeout'
            $ui.PingText.Foreground = $brushBad
        } else {
            $ui.PingText.Text = "$ms ms"
            $ui.PingText.Foreground = if ($ms -lt 60) { $brushGood } elseif ($ms -lt 150) { $brushMid } else { $brushBad }
        }

        $ok = @($state.History | Where-Object { $null -ne $_ })
        $lost = $state.History.Count - $ok.Count
        $loss = if ($state.History.Count) { 100.0 * $lost / $state.History.Count } else { 0 }
        $ui.LossText.Text = 'loss {0:0}% ({1}s)' -f $loss, $state.History.Count
        if ($ok.Count) {
            $m = $ok | Measure-Object -Average -Minimum -Maximum
            $ui.AvgText.Text = 'min {0} / avg {1:0} / max {2}' -f $m.Minimum, $m.Average, $m.Maximum
        }
        Draw-Spark
    }
    if (-not $state.Task) {
        try { $state.Task = $state.Ping.SendPingAsync($Target, $TimeoutMs) }
        catch {
            # e.g. no network or the host name cannot be resolved: count it as a lost ping
            $state.Task = $null
            $state.History.Add($null)
            while ($state.History.Count -gt $state.MaxPoints) { $state.History.RemoveAt(0) }
            $ui.PingText.Text = 'error'
            $ui.PingText.Foreground = $brushBad
            Draw-Spark
        }
    }
}

function Draw-Spark {
    $w = $ui.SparkCanvas.ActualWidth
    $h = $ui.SparkCanvas.ActualHeight
    if ($w -le 0 -or $h -le 0) { return }
    $vals = $state.History
    $ok = @($vals | Where-Object { $null -ne $_ })
    $max = 100
    if ($ok.Count) { $max = [Math]::Max(100, ($ok | Measure-Object -Maximum).Maximum) }
    $pts = New-Object System.Windows.Media.PointCollection
    $step = $w / ($state.MaxPoints - 1)
    $offset = $state.MaxPoints - $vals.Count
    for ($i = 0; $i -lt $vals.Count; $i++) {
        $v = $vals[$i]
        $y = if ($null -eq $v) { 1 } else { $h - 2 - (($h - 4) * $v / $max) }
        $pts.Add((New-Object System.Windows.Point((($offset + $i) * $step), $y)))
    }
    $ui.Spark.Points = $pts
    $last = $vals[$vals.Count - 1]
    $ui.Spark.Stroke = if ($null -eq $last) { $brushBad } elseif ($last -lt 60) { $brushGood } elseif ($last -lt 150) { $brushMid } else { $brushBad }
}

function Update-Net {
    $now = [DateTime]::UtcNow
    $cur = Get-Counters
    $dt = ($now - $state.PrevTime).TotalSeconds
    if ($dt -le 0) { return }
    $din = 0.0; $dout = 0.0
    foreach ($id in $cur.Keys) {
        if ($state.Prev.ContainsKey($id)) {
            $a = $cur[$id][0] - $state.Prev[$id][0]
            $b = $cur[$id][1] - $state.Prev[$id][1]
            if ($a -gt 0) { $din += $a }   # counters can reset when an adapter reconnects
            if ($b -gt 0) { $dout += $b }
        }
    }
    $state.Prev = $cur
    $state.PrevTime = $now
    $state.TotalIn += $din
    $state.TotalOut += $dout
    $ui.DownText.Text  = Format-Rate ($din / $dt)
    $ui.UpText.Text    = Format-Rate ($dout / $dt)
    $ui.DownTotal.Text = Format-Bytes $state.TotalIn
    $ui.UpTotal.Text   = Format-Bytes $state.TotalOut
}

# ---------- window behaviour ----------
function Save-Position {
    $cfg.Left = [Math]::Round($win.Left)
    $cfg.Top  = [Math]::Round($win.Top)
    Save-Settings
}

# DragMove returns when the mouse button is released, so save right after it.
$win.Add_MouseLeftButtonDown({
    try { $win.DragMove() } catch { }
    Save-Position
})
$ui.PinBtn.Add_Click({ Set-Pinned (-not $cfg.Pinned) })
$menuTop.Add_Click({ Set-Pinned $menuTop.IsChecked })
$menuReset.Add_Click({ $state.TotalIn = 0.0; $state.TotalOut = 0.0; $state.History.Clear() })
$menuExit.Add_Click({ $win.Close() })

$win.Add_Loaded({
    # Use the saved position if the widget would still be visible there
    # (a monitor may have been unplugged since), otherwise the top right corner.
    $vl = [System.Windows.SystemParameters]::VirtualScreenLeft
    $vt = [System.Windows.SystemParameters]::VirtualScreenTop
    $vw = [System.Windows.SystemParameters]::VirtualScreenWidth
    $vh = [System.Windows.SystemParameters]::VirtualScreenHeight
    $x = $cfg.Left; $y = $cfg.Top
    $visible = ($null -ne $x -and $null -ne $y -and
                $x -ge $vl - $win.ActualWidth + 40 -and $x -le $vl + $vw - 40 -and
                $y -ge $vt -and $y -le $vt + $vh - 40)
    if ($visible) {
        $win.Left = $x
        $win.Top  = $y
    } else {
        $wa = [System.Windows.SystemParameters]::WorkArea
        $win.Left = $wa.Right - $win.ActualWidth - 16
        $win.Top  = $wa.Top + 16
    }
})

$timer = New-Object System.Windows.Threading.DispatcherTimer
$timer.Interval = [TimeSpan]::FromMilliseconds($IntervalMs)
$timer.Add_Tick({
    try { Update-Ping } catch { }
    try { Update-Net } catch { }
})

$win.Add_Closed({
    $timer.Stop()
    $state.Ping.Dispose()
    $mutex.ReleaseMutex()
})

Set-Pinned $cfg.Pinned
$timer.Start()
Update-Ping
[void]$win.ShowDialog()
