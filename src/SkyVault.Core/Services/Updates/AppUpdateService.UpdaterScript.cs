namespace SkyVault.Core.Services;

public sealed partial class AppUpdateService
{
    private static string BuildVisibleUpdaterScript()
    {
        return """"
            param(
                [Parameter(Mandatory = $true)]
                [string]$ConfigPath
            )

            $ErrorActionPreference = 'Stop'

            function Remove-TempUpdateFiles {
                param($Cfg, [bool]$PreserveFailureLog = $false)
                Start-Sleep -Milliseconds 600
                if ($PreserveFailureLog -and $Cfg.InstallLogPath -and (Test-Path -LiteralPath $Cfg.InstallLogPath) -and $Cfg.PersistedFailureLogPath) {
                    try {
                        $destDir = [System.IO.Path]::GetDirectoryName($Cfg.PersistedFailureLogPath)
                        if ($destDir) { New-Item -ItemType Directory -Force -Path $destDir | Out-Null }
                        Copy-Item -LiteralPath $Cfg.InstallLogPath -Destination $Cfg.PersistedFailureLogPath -Force -ErrorAction SilentlyContinue
                    } catch { }
                }
                foreach ($p in @($Cfg.InstallerPath, $Cfg.InstallLogPath, $Cfg.ReadySignalPath, $Cfg.ConfigPath, $Cfg.ScriptPath)) {
                    if ($p -and (Test-Path -LiteralPath $p)) {
                        Remove-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue
                    }
                }
            }

            if (-not (Test-Path -LiteralPath $ConfigPath)) { exit 1 }
            $cfg = Get-Content -LiteralPath $ConfigPath -Raw -Encoding UTF8 | ConvertFrom-Json

            function Get-SkyVaultTargetProcesses {
                param($Cfg)
                $result = @()
                $targetExe = if ($Cfg.AppExePath) { $Cfg.AppExePath.ToLowerInvariant() } else { '' }
                foreach ($proc in (Get-Process -Name 'SkyVault' -ErrorAction SilentlyContinue)) {
                    if ($proc.Id -eq [int]$Cfg.CurrentProcessId) {
                        $result += $proc
                        continue
                    }
                    try {
                        $pPath = $proc.Path
                        if ($pPath -and $targetExe -and $pPath.ToLowerInvariant() -eq $targetExe) {
                            $result += $proc
                        }
                    } catch { }
                }
                return $result
            }

            function Stop-LingeringSkyVaultProcesses {
                param($Cfg)
                $procs = Get-SkyVaultTargetProcesses -Cfg $Cfg
                foreach ($p in $procs) {
                    try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { }
                }
                if ($procs.Count -gt 0) {
                    Start-Sleep -Milliseconds 450
                }
            }

            function Build-InnoArgs {
                param($Cfg, [bool]$SilentUiFallback, [bool]$UseAllUsers)
                $modeArg = if ($SilentUiFallback) { '/SILENT' } else { '/VERYSILENT' }
                $scopeArg = if ($UseAllUsers) { '/ALLUSERS' } else { '/CURRENTUSER' }
                $list = @(
                    $modeArg,
                    '/SUPPRESSMSGBOXES',
                    '/NORESTART',
                    '/SP-',
                    '/CLOSEAPPLICATIONS',
                    $scopeArg,
                    "/DIR=""$($Cfg.TargetDir)"""
                )
                if (-not $SilentUiFallback -and $Cfg.InstallLogPath) {
                    $list += "/LOG=""$($Cfg.InstallLogPath)"""
                }
                return $list
            }

            function Invoke-FallbackSilentUiInstaller {
                param($Cfg)
                for ($i = 0; $i -lt 30; $i++) {
                    $running = Get-SkyVaultTargetProcesses -Cfg $Cfg
                    if ($running.Count -eq 0) { break }
                    Start-Sleep -Milliseconds 200
                }
                Stop-LingeringSkyVaultProcesses -Cfg $Cfg
                $useAdmin = [bool]$Cfg.NeedsElevation -or [bool]$Cfg.IsAllUsersInstall
                $argsList = Build-InnoArgs -Cfg $Cfg -SilentUiFallback $true -UseAllUsers $useAdmin
                try {
                    if ($useAdmin) {
                        Start-Process -FilePath $Cfg.InstallerPath -ArgumentList $argsList -Verb RunAs -Wait
                    } else {
                        $proc = Start-Process -FilePath $Cfg.InstallerPath -ArgumentList $argsList -Wait -PassThru
                        if ($null -ne $proc -and $proc.ExitCode -eq 5) {
                            $elevArgs = Build-InnoArgs -Cfg $Cfg -SilentUiFallback $true -UseAllUsers $true
                            Start-Process -FilePath $Cfg.InstallerPath -ArgumentList $elevArgs -Verb RunAs -Wait
                        }
                    }
                } catch { }
                if (Test-Path -LiteralPath $Cfg.AppExePath) {
                    Start-Process -FilePath $Cfg.AppExePath -ArgumentList '--post-update' -WorkingDirectory $Cfg.TargetDir
                }
                Remove-TempUpdateFiles -Cfg $Cfg -PreserveFailureLog $false
            }

            try {
                Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
            } catch {
                try { Set-Content -LiteralPath $cfg.ReadySignalPath -Value 'fallback' -Encoding UTF8 -ErrorAction SilentlyContinue } catch { }
                Invoke-FallbackSilentUiInstaller -Cfg $cfg
                exit 0
            }

            $isDark = [bool]$cfg.IsDarkTheme
            $bgMain       = if ($isDark) { '#0B1220' } else { '#F8FAFC' }
            $bgCard       = if ($isDark) { '#131E32' } else { '#FFFFFF' }
            $borderCard   = if ($isDark) { '#2A3B54' } else { '#CBD5E1' }
            $fgPrimary    = if ($isDark) { '#F8FAFC' } else { '#0F172A' }
            $fgSecondary  = if ($isDark) { '#94A3B8' } else { '#475569' }
            $accentHex    = if ($isDark) { '#38BDF8' } else { '#0284C7' }
            $accentStrong = if ($isDark) { '#0284C7' } else { '#0369A1' }
            $emeraldHex   = if ($isDark) { '#10B981' } else { '#059669' }
            $trackBg      = if ($isDark) { '#1E293B' } else { '#E2E8F0' }
            $errBg        = if ($isDark) { '#2D151B' } else { '#FEF2F2' }
            $errBorder    = if ($isDark) { '#7F1D1D' } else { '#FCA5A5' }
            $errText      = if ($isDark) { '#FCA5A5' } else { '#B91C1C' }

            $xaml = @"
            <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    Width="500"
                    Height="326"
                    WindowStartupLocation="CenterScreen"
                    ResizeMode="NoResize"
                    ShowInTaskbar="True"
                    Background="$bgMain"
                    Foreground="$fgPrimary"
                    FontFamily="Segoe UI">
                <Grid Margin="22,18,22,18">
                    <Grid.RowDefinitions>
                        <RowDefinition Height="Auto" />
                        <RowDefinition Height="Auto" />
                        <RowDefinition Height="*" />
                        <RowDefinition Height="Auto" />
                    </Grid.RowDefinitions>

                    <!-- Header -->
                    <Grid Grid.Row="0" Margin="0,0,0,14">
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="Auto" />
                            <ColumnDefinition Width="*" />
                            <ColumnDefinition Width="Auto" />
                        </Grid.ColumnDefinitions>
                        <Border Grid.Column="0" Width="38" Height="38" CornerRadius="10" Background="$accentStrong" VerticalAlignment="Center" Margin="0,0,12,0">
                            <Viewbox Width="22" Height="22">
                                <Path Data="M4,2 A2.2,2.2 0 1,0 4,6.4 A2.2,2.2 0 1,0 4,2 Z M20,2 A2.2,2.2 0 1,0 20,6.4 A2.2,2.2 0 1,0 20,2 Z M4,17.6 A2.2,2.2 0 1,0 4,22 A2.2,2.2 0 1,0 4,17.6 Z M20,17.6 A2.2,2.2 0 1,0 20,22 A2.2,2.2 0 1,0 20,17.6 Z M5.6,5.6 L10,10 L14,10 L18.4,5.6 M5.6,18.4 L10,14 L14,14 L18.4,18.4 M9.5,9.5 L14.5,9.5 L15.5,12 L14.5,14.5 L9.5,14.5 L8.5,12 Z"
                                      Stroke="White" StrokeThickness="1.8" Fill="Transparent" />
                            </Viewbox>
                        </Border>
                        <StackPanel Grid.Column="1" VerticalAlignment="Center">
                            <TextBlock x:Name="HeadlineText" FontSize="15.5" FontWeight="Bold" Foreground="$fgPrimary" TextTrimming="CharacterEllipsis" />
                            <TextBlock x:Name="SubtitleText" FontSize="12" Foreground="$fgSecondary" Margin="0,2,0,0" />
                        </StackPanel>
                        <Border Grid.Column="2" Padding="10,4" CornerRadius="12" VerticalAlignment="Center" Background="$bgCard" BorderBrush="$borderCard" BorderThickness="1">
                            <TextBlock x:Name="PercentBadgeText" Text="62%" FontSize="12" FontWeight="Bold" Foreground="$accentHex" />
                        </Border>
                    </Grid>

                    <!-- Steps Card -->
                    <Border Grid.Row="1" Background="$bgCard" BorderBrush="$borderCard" BorderThickness="1" CornerRadius="10" Padding="14,11" Margin="0,0,0,14">
                        <StackPanel>
                            <StackPanel Orientation="Horizontal" Margin="0,0,0,6">
                                <TextBlock x:Name="Step1Mark" Text="[OK]" Width="34" FontSize="11.5" FontWeight="Bold" Foreground="$emeraldHex" />
                                <TextBlock x:Name="Step1Label" FontSize="12" Foreground="$fgSecondary" />
                            </StackPanel>
                            <StackPanel Orientation="Horizontal" Margin="0,0,0,6">
                                <TextBlock x:Name="Step2Mark" Text="[OK]" Width="34" FontSize="11.5" FontWeight="Bold" Foreground="$emeraldHex" />
                                <TextBlock x:Name="Step2Label" FontSize="12" Foreground="$fgSecondary" />
                            </StackPanel>
                            <StackPanel Orientation="Horizontal" Margin="0,0,0,6">
                                <TextBlock x:Name="Step3Mark" Text="[..]" Width="34" FontSize="11.5" FontWeight="Bold" Foreground="$accentHex" />
                                <TextBlock x:Name="Step3Label" FontSize="12" FontWeight="SemiBold" Foreground="$fgPrimary" />
                            </StackPanel>
                            <StackPanel Orientation="Horizontal">
                                <TextBlock x:Name="Step4Mark" Text="[  ]" Width="34" FontSize="11.5" FontWeight="Bold" Foreground="$fgSecondary" />
                                <TextBlock x:Name="Step4Label" FontSize="12" Foreground="$fgSecondary" />
                            </StackPanel>
                        </StackPanel>
                    </Border>

                    <!-- Progress & Live Status -->
                    <StackPanel Grid.Row="2" VerticalAlignment="Top">
                        <TextBlock x:Name="StageText" FontSize="12.5" FontWeight="SemiBold" Foreground="$fgPrimary" TextTrimming="CharacterEllipsis" Margin="0,0,0,8" />
                        <ProgressBar x:Name="MainProgressBar" Minimum="0" Maximum="100" Value="62" Height="10" Background="$trackBg" Foreground="$accentHex" BorderThickness="0" />
                        <TextBlock x:Name="DetailText" FontSize="11" Foreground="$fgSecondary" TextTrimming="CharacterEllipsis" Margin="0,6,0,0" />
                    </StackPanel>

                    <!-- Error Box + Buttons (only on failure) -->
                    <Border x:Name="ErrorPanel" Grid.Row="3" Visibility="Collapsed" Background="$errBg" BorderBrush="$errBorder" BorderThickness="1" CornerRadius="8" Padding="10,8" Margin="0,8,0,0">
                        <Grid>
                            <Grid.ColumnDefinitions>
                                <ColumnDefinition Width="*" />
                                <ColumnDefinition Width="Auto" />
                            </Grid.ColumnDefinitions>
                            <TextBlock x:Name="ErrorText" Grid.Column="0" FontSize="11.5" Foreground="$errText" TextWrapping="Wrap" VerticalAlignment="Center" Margin="0,0,10,0" />
                            <StackPanel Grid.Column="1" Orientation="Horizontal" VerticalAlignment="Center">
                                <Button x:Name="ReopenBtn" Padding="10,5" Margin="0,0,6,0" Background="$accentStrong" Foreground="White" BorderThickness="0" />
                                <Button x:Name="CloseBtn" Padding="10,5" Background="$bgCard" Foreground="$fgPrimary" BorderBrush="$borderCard" BorderThickness="1" />
                            </StackPanel>
                        </Grid>
                    </Border>
                </Grid>
            </Window>
            "@

            $reader = New-Object System.Xml.XmlNodeReader ([xml]$xaml)
            $window = [Windows.Markup.XamlReader]::Load($reader)
            $window.Title = $cfg.WindowTitle

            if ($null -ne $cfg.WindowLeft -and $null -ne $cfg.WindowTop) {
                $window.WindowStartupLocation = 'Manual'
                $window.Left = [double]$cfg.WindowLeft
                $window.Top = [double]$cfg.WindowTop
            }

            $headlineText     = $window.FindName('HeadlineText')
            $subtitleText     = $window.FindName('SubtitleText')
            $percentBadgeText = $window.FindName('PercentBadgeText')
            $step1Mark        = $window.FindName('Step1Mark')
            $step1Label       = $window.FindName('Step1Label')
            $step2Mark        = $window.FindName('Step2Mark')
            $step2Label       = $window.FindName('Step2Label')
            $step3Mark        = $window.FindName('Step3Mark')
            $step3Label       = $window.FindName('Step3Label')
            $step4Mark        = $window.FindName('Step4Mark')
            $step4Label       = $window.FindName('Step4Label')
            $stageText        = $window.FindName('StageText')
            $mainProgressBar  = $window.FindName('MainProgressBar')
            $detailText       = $window.FindName('DetailText')
            $errorPanel       = $window.FindName('ErrorPanel')
            $errorText        = $window.FindName('ErrorText')
            $reopenBtn        = $window.FindName('ReopenBtn')
            $closeBtn         = $window.FindName('CloseBtn')

            $brushConverter = New-Object System.Windows.Media.BrushConverter
            $emeraldBrush   = $brushConverter.ConvertFromString($emeraldHex)
            $accentBrush    = $brushConverter.ConvertFromString($accentHex)
            $primaryBrush   = $brushConverter.ConvertFromString($fgPrimary)
            $secondaryBrush = $brushConverter.ConvertFromString($fgSecondary)

            $headlineText.Text = $cfg.Headline
            $subtitleText.Text = $cfg.Subtitle
            $step1Label.Text   = $cfg.StepDownload
            $step2Label.Text   = $cfg.StepVerify
            $step3Label.Text   = $cfg.StepInstall
            $step4Label.Text   = $cfg.StepRelaunch
            $stageText.Text    = $cfg.StageWaitingExit
            $reopenBtn.Content = $cfg.BtnReopen
            $closeBtn.Content  = $cfg.BtnClose

            $state = [hashtable]::Synchronized(@{
                Phase = 'WaitExit'
                WaitTicks = 0
                InstallerProcess = $null
                LastLogOffset = [long]0
                ExtractedCount = 0
                RelaunchTicks = 0
                Finished = $false
                HasError = $false
                TriedElevated = ([bool]$cfg.NeedsElevation -or [bool]$cfg.IsAllUsersInstall)
                UseElevationNext = ([bool]$cfg.NeedsElevation -or [bool]$cfg.IsAllUsersInstall)
            })

            function Set-UiProgress {
                param([double]$Pct, [string]$Stage, [string]$Detail = '')
                $clamped = [Math]::Max(0.0, [Math]::Min(100.0, $Pct))
                $mainProgressBar.Value = $clamped
                $percentBadgeText.Text = "$([int][Math]::Round($clamped))%"
                if ($Stage) { $stageText.Text = $Stage }
                $detailText.Text = $Detail
            }

            function Show-UpdateError {
                param([string]$Message)
                $state.HasError = $true
                $state.Finished = $true
                $errorText.Text = $Message
                $errorPanel.Visibility = 'Visible'
                $mainProgressBar.IsIndeterminate = $false
                $window.Height = 388
            }

            $closeBtn.Add_Click({
                $window.Close()
            })

            $reopenBtn.Add_Click({
                if (Test-Path -LiteralPath $cfg.AppExePath) {
                    Start-Process -FilePath $cfg.AppExePath -WorkingDirectory $cfg.TargetDir
                }
                $window.Close()
            })

            $window.Add_Closing({
                param($senderObj, $cancelArgs)
                if (-not $state.Finished) {
                    $cancelArgs.Cancel = $true
                }
            })

            $window.Add_ContentRendered({
                try { Set-Content -LiteralPath $cfg.ReadySignalPath -Value 'ready' -Encoding UTF8 -ErrorAction SilentlyContinue } catch { }
            })

            $timer = New-Object System.Windows.Threading.DispatcherTimer
            $timer.Interval = [TimeSpan]::FromMilliseconds(140)
            $timer.Add_Tick({
                if ($state.Finished) {
                    $timer.Stop()
                    return
                }

                try {
                    if ($state.Phase -eq 'WaitExit') {
                        $state.WaitTicks++
                        $running = Get-SkyVaultTargetProcesses -Cfg $cfg
                        if ($running.Count -eq 0 -or $state.WaitTicks -ge 35) {
                            if ($running.Count -gt 0) {
                                Stop-LingeringSkyVaultProcesses -Cfg $cfg
                            }
                            $state.Phase = 'StartInstaller'
                            Set-UiProgress -Pct 66 -Stage $(if ($state.UseElevationNext) { $cfg.StageWaitingUac } else { $cfg.StageInstalling })
                        } else {
                            $pct = [Math]::Min(65, 62 + ($state.WaitTicks * 0.15))
                            Set-UiProgress -Pct $pct -Stage $cfg.StageWaitingExit
                        }
                        return
                    }

                    if ($state.Phase -eq 'StartInstaller') {
                        $useElev = [bool]$state.UseElevationNext
                        $state.TriedElevated = $state.TriedElevated -or $useElev
                        $state.LastLogOffset = [long]0
                        $state.ExtractedCount = 0
                        if ($cfg.InstallLogPath -and (Test-Path -LiteralPath $cfg.InstallLogPath)) {
                            Remove-Item -LiteralPath $cfg.InstallLogPath -Force -ErrorAction SilentlyContinue
                        }
                        $argsList = Build-InnoArgs -Cfg $cfg -SilentUiFallback $false -UseAllUsers $useElev
                        try {
                            if ($useElev) {
                                $state.InstallerProcess = Start-Process -FilePath $cfg.InstallerPath -ArgumentList $argsList -Verb RunAs -PassThru
                            } else {
                                $state.InstallerProcess = Start-Process -FilePath $cfg.InstallerPath -ArgumentList $argsList -PassThru
                            }
                            $state.Phase = 'Installing'
                            Set-UiProgress -Pct 68 -Stage $cfg.StageInstalling
                        } catch {
                            $timer.Stop()
                            Show-UpdateError -Message $cfg.StageUacCancelled
                        }
                        return
                    }

                    if ($state.Phase -eq 'Installing') {
                        $ip = $state.InstallerProcess
                        if ($cfg.InstallLogPath -and (Test-Path -LiteralPath $cfg.InstallLogPath)) {
                            try {
                                $fs = [System.IO.FileStream]::new($cfg.InstallLogPath, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
                                try {
                                    if ($fs.Length -gt $state.LastLogOffset) {
                                        $fs.Seek($state.LastLogOffset, [System.IO.SeekOrigin]::Begin) | Out-Null
                                        $sr = [System.IO.StreamReader]::new($fs, [System.Text.Encoding]::UTF8, $true)
                                        $chunk = $sr.ReadToEnd()
                                        $state.LastLogOffset = $fs.Position
                                        $lastFile = ''
                                        foreach ($line in ($chunk -split "`r?`n")) {
                                            if ($line -match 'Dest filename:\s*(.+)$') {
                                                $state.ExtractedCount++
                                                $lastFile = [System.IO.Path]::GetFileName($Matches[1].Trim())
                                            }
                                        }
                                        $pct = 68.0 + (25.0 * (1.0 - [Math]::Exp(-$state.ExtractedCount / 110.0)))
                                        if ($lastFile) {
                                            Set-UiProgress -Pct $pct -Stage $cfg.StageInstalling -Detail "$($cfg.StageInstallingFilePrefix) $lastFile"
                                        } else {
                                            Set-UiProgress -Pct $pct -Stage $cfg.StageInstalling -Detail $detailText.Text
                                        }
                                    }
                                } finally {
                                    $fs.Dispose()
                                }
                            } catch { }
                        }

                        if ($null -ne $ip -and $ip.HasExited) {
                            $exitCode = $ip.ExitCode
                            if ($exitCode -eq 0) {
                                $step3Mark.Text = '[OK]'
                                $step3Mark.Foreground = $emeraldBrush
                                $step3Label.FontWeight = 'Normal'
                                $step3Label.Foreground = $secondaryBrush
                                $step4Mark.Text = '[..]'
                                $step4Mark.Foreground = $accentBrush
                                $step4Label.FontWeight = 'SemiBold'
                                $step4Label.Foreground = $primaryBrush
                                Set-UiProgress -Pct 96 -Stage $cfg.StageRelaunching -Detail $cfg.StageFinalizing

                                if (Test-Path -LiteralPath $cfg.AppExePath) {
                                    Start-Process -FilePath $cfg.AppExePath -ArgumentList '--post-update' -WorkingDirectory $cfg.TargetDir
                                }
                                $state.Phase = 'Relaunching'
                            } elseif ($exitCode -eq 5 -and -not $state.TriedElevated) {
                                # Automatic UAC elevation retry when Inno Setup hits Access Denied (e.g. HKLM All-Users install in custom folder)
                                Stop-LingeringSkyVaultProcesses -Cfg $cfg
                                $state.UseElevationNext = $true
                                $state.Phase = 'StartInstaller'
                                Set-UiProgress -Pct 66 -Stage $cfg.StageWaitingUac
                            } else {
                                $timer.Stop()
                                $msg = [string]::Format($cfg.StageFailedFormat, $exitCode)
                                Show-UpdateError -Message $msg
                            }
                        }
                        return
                    }

                    if ($state.Phase -eq 'Relaunching') {
                        $state.RelaunchTicks++
                        if ($state.RelaunchTicks -ge 4) {
                            $step4Mark.Text = '[OK]'
                            $step4Mark.Foreground = $emeraldBrush
                            $mainProgressBar.Foreground = $emeraldBrush
                            $percentBadgeText.Foreground = $emeraldBrush
                            Set-UiProgress -Pct 100 -Stage $cfg.StageCompleted -Detail ''
                        }
                        if ($state.RelaunchTicks -ge 10) {
                            $state.Finished = $true
                            $timer.Stop()
                            $window.Close()
                        }
                        return
                    }
                } catch {
                    $timer.Stop()
                    Show-UpdateError -Message $_.Exception.Message
                }
            })

            try {
                $timer.Start()
                $null = $window.ShowDialog()
            } finally {
                $timer.Stop()
                Remove-TempUpdateFiles -Cfg $cfg -PreserveFailureLog ([bool]$state.HasError)
            }
            """";
    }
}
