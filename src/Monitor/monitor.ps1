$ErrorActionPreference = 'SilentlyContinue'
$Headless = ($env:MON_HEADLESS -eq '1')
$Inv      = [Globalization.CultureInfo]::InvariantCulture
$Root     = $env:MON_ROOT
$Interval = [int]$env:MON_INTERVAL
if ($Interval -lt 2) { $Interval = 5 }
$LhmUrl   = 'http://localhost:8085/data.json'
$LogDir   = Join-Path $Root 'logs'
$CrashDir = Join-Path $Root 'crashes'
$StateFile = Join-Path $Root 'state.json'
New-Item -ItemType Directory -Force -Path $LogDir, $CrashDir | Out-Null
$Utf8Bom = New-Object Text.UTF8Encoding $true
$Utf8    = New-Object Text.UTF8Encoding $false

# ---------- Только один экземпляр ----------
$created = $false
$script:Mutex = New-Object Threading.Mutex($true, 'Global\HWMonitorSingleInstance', [ref]$created)
if (-not $created) { if (-not $Headless) { Write-Host 'Монитор уже запущен в другом окне.' -ForegroundColor Yellow }; return }

# ---------- Запись на диск сразу, без кэша (переживает внезапное выключение) ----------
function Append-Durable([string]$Path, [string]$Text) {
    $new = -not (Test-Path $Path)
    $fs = New-Object IO.FileStream($Path, [IO.FileMode]::Append, [IO.FileAccess]::Write, [IO.FileShare]::ReadWrite, 4096, [IO.FileOptions]::WriteThrough)
    try {
        if ($new) { $pre = $Utf8Bom.GetPreamble(); $fs.Write($pre, 0, $pre.Length) }
        $b = $Utf8.GetBytes($Text + "`r`n")
        $fs.Write($b, 0, $b.Length)
        $fs.Flush($true)
    } finally { $fs.Dispose() }
}

$script:Cooldown = @{}
function Alert([string]$Level, [string]$Key, [string]$Msg, [int]$CooldownSec = 300, [switch]$Quiet) {
    $now = Get-Date
    if ($Key) {
        if ($script:Cooldown.ContainsKey($Key) -and ($now - $script:Cooldown[$Key]).TotalSeconds -lt $CooldownSec) { return }
        $script:Cooldown[$Key] = $now
    }
    $line = '{0:yyyy-MM-dd HH:mm:ss} [{1}] {2}' -f $now, $Level, $Msg
    Append-Durable (Join-Path $LogDir ('events_{0:yyyy-MM-dd}.log' -f $now)) $line
    if ($Quiet -or $Headless) { return }
    $color = switch ($Level) { 'CRIT' {'Red'} 'WARN' {'Yellow'} default {'Cyan'} }
    $w = [Math]::Max(40, [Console]::WindowWidth - 1)
    Write-Host ("`r" + $line.PadRight($w)) -ForegroundColor $color
    if ($Level -eq 'CRIT') { [Console]::Beep(1200, 400) }
}

function Num($s) {
    if ($null -eq $s) { return $null }
    if ("$s" -match '-?\d+(?:[.,]\d+)?') { return [double]::Parse($matches[0].Replace(',', '.'), $Inv) }
    $null
}
function Short($e) {
    $m = $e.Message
    if (-not $m) { $m = '(данные: ' + (($e.Properties | ForEach-Object { $_.Value }) -join ', ') + ')' }
    $m = $m -replace '\s+', ' '
    if ($m.Length -gt 230) { $m = $m.Substring(0, 230) + '...' }
    $m
}

# ---------- Отчёт о прошлом сеансе (после внезапного выключения) ----------
function Check-PreviousSession {
    $boot = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime
    if (-not (Test-Path $StateFile)) { return }
    $st = Get-Content $StateFile -Raw | ConvertFrom-Json
    if (-not $st.lastSample) { return }
    $ls = $st.lastSample
    $last = if ($ls -is [datetime]) { $ls } else { [datetime]::Parse([string]$ls, $Inv, [Globalization.DateTimeStyles]::RoundtripKind) }
    # Программа в трее отмечается каждые 10 с, даже если сам сбор данных завис (например, на зависшем видеодрайвере).
    $lastSampleTime = $last
    $aliveFile = Join-Path $Root 'alive.txt'
    if (Test-Path $aliveFile) {
        $al = [datetime]::MinValue
        if ([datetime]::TryParseExact((Get-Content $aliveFile -Raw).Trim(), 'yyyy-MM-dd HH:mm:ss', $Inv, [Globalization.DateTimeStyles]::None, [ref]$al) -and $al -gt $last -and $al -lt $boot) { $last = $al }
    }
    if ($last -ge $boot) { return }

    $k41   = @(Get-WinEvent -FilterHashtable @{LogName='System'; ProviderName='Microsoft-Windows-Kernel-Power'; Id=41; StartTime=$boot.AddMinutes(-2)} -MaxEvents 1)
    $clean = @(Get-WinEvent -FilterHashtable @{LogName='System'; ProviderName='EventLog'; Id=6006; StartTime=$last.AddMinutes(-2); EndTime=$boot} -MaxEvents 1)
    if ($k41.Count -eq 0 -and $clean.Count -gt 0) {
        Alert 'INFO' '' ('Прошлый сеанс завершён штатно (последняя запись монитора {0:yyyy-MM-dd HH:mm:ss})' -f $last)
        return
    }

    $R = New-Object Collections.Generic.List[string]
    $R.Add('================ НЕШТАТНОЕ ЗАВЕРШЕНИЕ РАБОТЫ ================')
    $R.Add(('Последняя запись монитора: {0:yyyy-MM-dd HH:mm:ss}' -f $last))
    $R.Add(('Следующая загрузка Windows: {0:yyyy-MM-dd HH:mm:ss}' -f $boot))
    if (($last - $lastSampleTime).TotalSeconds -gt 60) {
        $R.Add(('ВНИМАНИЕ: замеры перестали писаться в {0:HH:mm:ss}, а программа ещё работала до {1:HH:mm:ss}. Сбор данных завис раньше сбоя — обычно так бывает, когда завис драйвер видеокарты.' -f $lastSampleTime, $last))
    }
    if ($k41.Count -gt 0) {
        $bc = [int64]$k41[0].Properties[0].Value
        $pb = ($k41[0].Properties.Count -gt 6) -and ([int64]$k41[0].Properties[6].Value -ne 0)
        $R.Add(('Kernel-Power 41: BugcheckCode=0x{0:X}  {1}' -f $bc, $(if ($bc -eq 0) { 'синего экрана НЕ было' } else { 'был синий экран' })))
        $R.Add('Кнопка питания удерживалась: ' + $(if ($pb) { 'ДА (зависание + принудительное выключение)' } else { 'нет (питание пропало само)' }))
    } else {
        $R.Add('Событие Kernel-Power 41 пока не найдено, но штатного выключения тоже не было.')
    }
    $R.Add('')
    $R.Add('---------------- Телеметрия за последние ~5 минут ----------------')
    if ($st.csv -and (Test-Path $st.csv)) {
        $R.Add((Get-Content $st.csv -TotalCount 1 -Encoding UTF8))
        Get-Content $st.csv -Tail 60 -Encoding UTF8 | ForEach-Object { $R.Add($_) }
    } else { $R.Add('(файл телеметрии не найден)') }
    $R.Add('')
    $R.Add('---------------- Последние события монитора ----------------')
    $ev = Join-Path $LogDir ('events_{0:yyyy-MM-dd}.log' -f $last)
    if (Test-Path $ev) { Get-Content $ev -Tail 40 -Encoding UTF8 | ForEach-Object { $R.Add($_) } }
    $R.Add('')
    $R.Add('---------------- Журнал System: 10 минут до отключения ----------------')
    $sys = @(Get-WinEvent -FilterHashtable @{LogName='System'; StartTime=$last.AddMinutes(-10); EndTime=$last.AddMinutes(3)} -MaxEvents 150 | Sort-Object TimeCreated)
    foreach ($e in $sys) { $R.Add(('{0:HH:mm:ss}  {1,-45} {2,6}  {3}' -f $e.TimeCreated, $e.ProviderName, $e.Id, (Short $e))) }

    $f = Join-Path $CrashDir ('crash_{0:yyyy-MM-dd_HH-mm-ss}.txt' -f $last)
    [IO.File]::WriteAllLines($f, $R, $Utf8Bom)
    Alert 'CRIT' '' ('ОБНАРУЖЕНО ВНЕЗАПНОЕ ВЫКЛЮЧЕНИЕ в ~{0:yyyy-MM-dd HH:mm:ss}. Отчёт: {1}' -f $last, $f)
}

# ---------- Видеокарта ----------
function Get-DGpu {
    Get-CimInstance Win32_PnPEntity -Filter "PNPClass='Display'" |
        Where-Object { $_.PNPDeviceID -like 'PCI\VEN_10DE*' -or $_.PNPDeviceID -like 'PCI\VEN_1002*' } |
        Select-Object -First 1
}
function Get-DState([string]$Id) {
    $p = Get-PnpDeviceProperty -InstanceId $Id -KeyName 'DEVPKEY_Device_PowerData'
    if ($p -and $p.Data -and $p.Data.Length -ge 8) {
        $s = [BitConverter]::ToInt32([byte[]]$p.Data, 4)
        if ($s -ge 1 -and $s -le 4) { return 'D' + ($s - 1) }
    }
    '?'
}

$Smi = @("$env:SystemRoot\System32\nvidia-smi.exe", "$env:ProgramFiles\NVIDIA Corporation\NVSMI\nvidia-smi.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
$script:SmiFields = 'temperature.gpu,utilization.gpu,utilization.memory,power.draw,clocks.gr,clocks.mem,pstate,clocks_event_reasons.active,memory.used'

function Run-Proc([string]$Exe, [string]$Arguments, [int]$TimeoutMs) {
    $psi = New-Object Diagnostics.ProcessStartInfo($Exe, $Arguments)
    $psi.UseShellExecute = $false; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true; $psi.CreateNoWindow = $true
    $p = [Diagnostics.Process]::Start($psi)
    $out = $p.StandardOutput.ReadToEndAsync()
    $err = $p.StandardError.ReadToEndAsync()
    if (-not $p.WaitForExit($TimeoutMs)) { try { $p.Kill() } catch {}; return $null }
    $out.Result + "`n" + $err.Result
}
function Query-Smi {
    $o = Run-Proc $Smi "--query-gpu=$($script:SmiFields) --format=csv,noheader,nounits" 8000
    if ($null -eq $o) { return 'TIMEOUT' }
    if ($o -match 'not a valid field|Invalid combination' -and $script:SmiFields -match 'clocks_event_reasons') {
        $script:SmiFields = $script:SmiFields -replace 'clocks_event_reasons', 'clocks_throttle_reasons'
        return Query-Smi
    }
    $v = @((($o.Trim() -split "`r?`n")[0]) -split ',\s*')
    if ($v.Count -lt 9) { return $null }
    ,$v
}
$ThrBits = @{ 0x8 = 'HW Slowdown'; 0x20 = 'SW Thermal'; 0x40 = 'HW Thermal'; 0x80 = 'HW Power Brake' }

# ---------- LibreHardwareMonitor ----------
function Read-Lhm {
    try { $j = Invoke-RestMethod -Uri $LhmUrl -TimeoutSec 2 } catch { return $null }
    $list = New-Object Collections.Generic.List[object]
    function Walk($n, [string]$path) {
        foreach ($c in @($n.Children)) {
            $p = if ($path) { "$path/$($c.Text)" } else { [string]$c.Text }
            if ($c.Value -and @($c.Children).Count -eq 0) { $list.Add([pscustomobject]@{ Path = $p; Text = [string]$c.Text; Value = [string]$c.Value }) }
            Walk $c $p
        }
    }
    Walk $j ''
    ,$list
}

# ---------- Журналы событий ----------
$Prov = 'nvlddmkm','Display','amdkmdag','amdwddmg','igfx','igfxn','Microsoft-Windows-DxgKrnl',
        'Microsoft-Windows-WHEA-Logger','Microsoft-Windows-Kernel-Power','Microsoft-Windows-Kernel-Processor-Power',
        'Microsoft-Windows-WER-SystemErrorReporting','Microsoft-Windows-Kernel-PnP','ACPI','Microsoft-Windows-Power-Troubleshooter'
$ProvX = ($Prov | ForEach-Object { "@Name='$_'" }) -join ' or '
$Noise = 'Microsoft-Windows-DistributedCOM','Microsoft-Windows-TPM-WMI','Microsoft-Windows-DriverFrameworks-UserMode'
$script:Seen = New-Object 'Collections.Generic.HashSet[string]'
$script:LastEvt = (Get-Date).AddMinutes(-2)

function Poll-Events {
    $since = $script:LastEvt.AddSeconds(-10).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ss.fffZ')
    $script:LastEvt = Get-Date
    $xs = "*[System[(Provider[$ProvX] or Level=1 or Level=2) and TimeCreated[@SystemTime>='$since']]]"
    $xa = "*[System[Provider[@Name='Windows Error Reporting'] and EventID=1001 and TimeCreated[@SystemTime>='$since']]]"
    $ev = @(Get-WinEvent -LogName System -FilterXPath $xs) + @(Get-WinEvent -LogName Application -FilterXPath $xa)
    foreach ($e in ($ev | Where-Object { $_ } | Sort-Object TimeCreated)) {
        if (-not $script:Seen.Add("$($e.LogName)#$($e.RecordId)")) { continue }
        $p = $e.ProviderName; $id = $e.Id; $lvRaw = [int]$e.Level
        $lv = if ($lvRaw -ge 1) { $lvRaw } else { 4 }
        $txt = '{0} {1}: {2}' -f $p, $id, (Short $e)
        if ($Noise -contains $p) { continue }
        switch -Regex ($p) {
            '^Microsoft-Windows-Kernel-Power$' {
                if ($id -eq 41) { Alert 'CRIT' '' $txt }
                elseif ($id -in 42, 107, 105, 109) { Alert 'INFO' '' $txt }
                elseif ($id -in 86, 91, 125, 137) { Alert 'WARN' "kp$id" $txt 120 }
                elseif ($lv -le 2) { Alert 'WARN' '' $txt }
                break
            }
            '^Microsoft-Windows-Kernel-Processor-Power$' { if ($id -eq 37) { Alert 'WARN' 'thr37' ('Троттлинг CPU прошивкой: ' + $txt) 300 }; break }
            '^Microsoft-Windows-Kernel-PnP$' { if ($lv -le 3) { Alert 'WARN' '' $txt }; break }
            '^Microsoft-Windows-Power-Troubleshooter$' { Alert 'INFO' '' $txt; break }
            '^Windows Error Reporting$' { if ($e.Message -match 'LiveKernelEvent|BlueScreen') { Alert 'CRIT' '' $txt }; break }
            '^(nvlddmkm|Display|amdkmdag|amdwddmg|igfx|igfxn|Microsoft-Windows-WHEA-Logger|Microsoft-Windows-WER-SystemErrorReporting)$' {
                if ($lv -le 3) { Alert 'CRIT' '' $txt }; break
            }
            '^Microsoft-Windows-DxgKrnl$' { if ($lv -le 3) { Alert 'WARN' '' $txt }; break }
            default { if ($lv -le 2) { Alert 'WARN' '' $txt } }
        }
    }
}

$script:Dumps = New-Object 'Collections.Generic.HashSet[string]'
function Poll-Dumps([switch]$Init) {
    foreach ($f in @(Get-ChildItem "$env:SystemRoot\Minidump", "$env:SystemRoot\LiveKernelReports" -Recurse -File)) {
        if ($script:Dumps.Add($f.FullName) -and -not $Init) {
            Alert 'CRIT' '' ('Новый дамп сбоя: {0} ({1:N1} МБ)' -f $f.FullName, ($f.Length / 1MB))
        }
    }
}

# ---------- Запись телеметрии: если файл занят (открыт в Excel), копим строки и дописываем позже ----------
$script:Pending = New-Object Collections.Generic.List[string]
function Write-Csv([string]$Path, [string]$Line) {
    $script:Pending.Add($Line)
    try {
        Append-Durable $Path ($script:Pending -join "`r`n")
        $script:Pending.Clear()
    } catch {
        if ($script:Pending.Count -gt 5000) { $script:Pending.RemoveRange(0, $script:Pending.Count - 5000) }
        Alert 'WARN' 'csvlock' ("Файл телеметрии занят (открыт в Excel?). Закройте его: {0} замеров ждут записи." -f $script:Pending.Count) 600
    }
}

# ---------- Сбор одного замера ----------
$Header = 'time;ac;batt_pct;batt_rate_mW;batt_mV;cpu_util;cpu_perf_pct;cpu_mhz;cpu_temp;hottest_temp;hottest_sensor;fans;dgpu_status;dgpu_pstate_pci;gpu_temp;gpu_util;gpu_mem_util;gpu_power_W;gpu_clk;gpu_mem_clk;gpu_pstate;gpu_throttle;gpu_mem_used_MB'
$script:Prev = @{}
$script:Cnt = @{ thr = 0; drain = 0 }
$script:LhmWarned = $false
$script:SmiNext = Get-Date

function Sample {
    $t = Get-Date
    $csv = Join-Path $LogDir ('telemetry_{0:yyyy-MM-dd}.csv' -f $t)
    if (-not (Test-Path $csv)) { Write-Csv $csv $Header }

    # Питание
    $bs = Get-CimInstance -Namespace root\wmi -ClassName BatteryStatus | Select-Object -First 1
    $wb = Get-CimInstance Win32_Battery | Select-Object -First 1
    $ac = ''; $rate = ''; $mv = ''
    if ($bs) {
        $ac = [int][bool]$bs.PowerOnline
        if ($bs.Charging) { $rate = [int]$bs.ChargeRate } elseif ($bs.Discharging) { $rate = -[int]$bs.DischargeRate } else { $rate = 0 }
        $mv = $bs.Voltage
    }
    $pct = if ($wb) { $wb.EstimatedChargeRemaining } else { '' }

    # CPU
    $c = Get-CimInstance Win32_PerfFormattedData_Counters_ProcessorInformation -Filter "Name='_Total'"
    $util = [int]$c.PercentProcessorUtility; if ($util -gt 100) { $util = 100 }
    $perf = [int]$c.PercentProcessorPerformance
    $mhz  = [int]([double]$c.ProcessorFrequency * $perf / 100)

    # Датчики LHM
    $cpuT = ''; $hotT = ''; $hotN = ''; $fans = ''; $lhmGpuT = ''
    $l = Read-Lhm
    if ($l) {
        $temps = @($l | Where-Object { $_.Value -match '\d.*C$' })
        $pk = $temps | Where-Object { $_.Text -eq 'CPU Package' } | Select-Object -First 1
        if (-not $pk) { $pk = $temps | Where-Object { $_.Text -like 'CPU Core*' -or $_.Text -like 'Core*' } | Sort-Object { Num $_.Value } -Descending | Select-Object -First 1 }
        if ($pk) { $cpuT = [int](Num $pk.Value) }
        $g = $temps | Where-Object { $_.Path -match 'NVIDIA|Quadro|GeForce|Radeon' -and $_.Text -match 'GPU Core|Core' } | Select-Object -First 1
        if ($g) { $lhmGpuT = [int](Num $g.Value) }
        $h = $temps | Sort-Object { Num $_.Value } -Descending | Select-Object -First 1
        if ($h) { $hotT = [int](Num $h.Value); $hotN = ($h.Path -split '/' | Select-Object -Last 2) -join '/' }
        $fans = (@($l | Where-Object { $_.Value -match 'RPM$' }) | ForEach-Object { '{0}={1}' -f $_.Text, [int](Num $_.Value) }) -join ' '
    } elseif (-not $script:LhmWarned) {
        $script:LhmWarned = $true
        Alert 'INFO' '' 'LibreHardwareMonitor не найден на порту 8085: температура CPU и вентиляторы не пишутся (температура GPU пишется через nvidia-smi).'
    }

    # Видеокарта
    $dg = Get-DGpu
    $gStat = 'ABSENT'; $dst = ''
    $gT = $lhmGpuT; $gU = ''; $gMU = ''; $gP = ''; $gClk = ''; $gMClk = ''; $gPs = ''; $gThr = ''; $gMem = ''
    if ($dg) {
        $ec = [int]$dg.ConfigManagerErrorCode
        $gStat = if ($ec -eq 0) { 'OK' } elseif ($ec -eq 22) { 'DISABLED' } else { 'ERR' + $ec }
        $dst = Get-DState $dg.PNPDeviceID
        # Опрос nvidia-smi будит видеокарту, поэтому в простое спрашиваем её раз в 30 с,
        # чтобы она могла уснуть, а под нагрузкой - каждый замер.
        if ($Smi -and $gStat -eq 'OK' -and $dst -eq 'D0' -and $t -ge $script:SmiNext) {
            $v = Query-Smi
            if ($v -eq 'TIMEOUT') {
                Alert 'CRIT' 'smi' 'nvidia-smi не ответил за 8 секунд: видеокарта, возможно, зависла' 60
            } elseif ($v) {
                $gT = $v[0]; $gU = $v[1]; $gMU = $v[2]; $gP = $v[3]; $gClk = $v[4]; $gMClk = $v[5]; $gPs = $v[6]; $gThr = $v[7]; $gMem = $v[8]
                $uN = Num $gU
                $script:SmiNext = if ($null -ne $uN -and $uN -ge 5) { $t } else { $t.AddSeconds(30) }
                if ($gThr -match '^0x[0-9a-fA-F]+$') {
                    $bits = [Convert]::ToUInt64($gThr.Substring(2), 16)
                    $why = @($ThrBits.Keys | Where-Object { $bits -band $_ } | ForEach-Object { $ThrBits[$_] })
                    if ($why.Count) { Alert 'WARN' 'gputhr' ('GPU замедляется аппаратно: ' + ($why -join ', ') + " (t=$gT°C, P=$gP W)") 120 }
                }
            }
        }
    }

    # Строка телеметрии
    $row = @($t.ToString('yyyy-MM-dd HH:mm:ss'), $ac, $pct, $rate, $mv, $util, $perf, $mhz, $cpuT, $hotT, $hotN, $fans,
             $gStat, $dst, $gT, $gU, $gMU, $gP, $gClk, $gMClk, $gPs, $gThr, $gMem) -join ';'
    Write-Csv $csv $row
    [IO.File]::WriteAllText($StateFile, (@{ lastSample = $t.ToString('o'); csv = $csv } | ConvertTo-Json), $Utf8)

    # Переходы и пороги
    if ($script:Prev.ContainsKey('ac') -and "$ac" -ne "$($script:Prev.ac)") {
        Alert 'INFO' '' $(if ("$ac" -eq '1') { 'Зарядка ПОДКЛЮЧЕНА' } else { 'Зарядка ОТКЛЮЧЕНА, работа от батареи' })
    }
    if ($script:Prev.ContainsKey('gs') -and $gStat -ne $script:Prev.gs) {
        Alert $(if ($gStat -eq 'OK' -or $gStat -eq 'DISABLED') { 'INFO' } else { 'CRIT' }) '' ("Состояние дискретной видеокарты: {0} -> {1}" -f $script:Prev.gs, $gStat)
    }
    if ($script:Prev.ContainsKey('ds') -and $dst -ne $script:Prev.ds -and $dst) {
        Alert 'INFO' '' ("dGPU питание: {0} -> {1}" -f $script:Prev.ds, $dst) -Quiet
    }
    $script:Prev = @{ ac = $ac; gs = $gStat; ds = $dst }

    if ("$ac" -eq '1' -and $rate -is [int] -and $rate -lt -1000) { $script:Cnt.drain++ } else { $script:Cnt.drain = 0 }
    if ($script:Cnt.drain -ge 3) { Alert 'WARN' 'drain' "Зарядка подключена, но батарея РАЗРЯЖАЕТСЯ ($rate мВт): блок питания не тянет нагрузку" 300 }

    if ($util -ge 40 -and $perf -gt 0 -and $perf -lt 60) { $script:Cnt.thr++ } else { $script:Cnt.thr = 0 }
    if ($script:Cnt.thr -ge 3) { Alert 'WARN' 'cputhr' "CPU сильно троттлит: частота $mhz МГц ($perf% от базовой) при нагрузке $util%" 300 }

    if ($cpuT -ne '') { if ([int]$cpuT -ge 95) { Alert 'CRIT' 'cput' "CPU $cpuT°C" 120 } elseif ([int]$cpuT -ge 90) { Alert 'WARN' 'cputw' "CPU $cpuT°C" 300 } }
    $gTn = Num $gT
    if ($null -ne $gTn) { if ($gTn -ge 90) { Alert 'CRIT' 'gput' "GPU $gTn°C" 120 } elseif ($gTn -ge 85) { Alert 'WARN' 'gputw' "GPU $gTn°C" 300 } }

    # Статус для иконки в трее
    $stTxt = @("time=$($t.ToString('HH:mm:ss'))", "ac=$ac", "batt=$pct", "rate=$rate", "cpu=$util", "mhz=$mhz", "cput=$cpuT",
               "gpu=$gStat", "pci=$dst", "gput=$gT", "gpuu=$gU", "gpup=$gP", "pstate=$gPs", "hot=$hotT", "hotname=$hotN") -join "`r`n"
    [IO.File]::WriteAllText((Join-Path $Root 'status.txt'), $stTxt, $Utf8)
    if ($Headless) { return }

    # Строка статуса в консоли
    $s = '{0:HH:mm:ss}  AC={1} Бат={2}% {3}мВт | CPU {4}% {5}МГц {6}°C | dGPU {7} {8} {9}°C {10}% {11}W {12}' -f
         $t, $ac, $pct, $rate, $util, $mhz, $(if ($cpuT -ne '') { $cpuT } else { '?' }), $gStat, $dst,
         $(if ("$gT" -ne '') { $gT } else { '-' }), $(if ("$gU" -ne '') { $gU } else { '-' }), $(if ("$gP" -ne '') { $gP } else { '-' }), $gPs
    $w = [Math]::Max(40, [Console]::WindowWidth - 1)
    if ($s.Length -gt $w) { $s = $s.Substring(0, $w) }
    Write-Host ("`r" + $s.PadRight($w)) -NoNewline
}

# ---------- Старт ----------
if (-not $Headless) {
    Write-Host "HW Monitor запущен. Логи: $Root   Интервал: $Interval с.   Остановить: Ctrl+C" -ForegroundColor Green
    if (-not $Smi) { Write-Host 'nvidia-smi не найден: метрики GPU писаться не будут.' -ForegroundColor Yellow }
}
$os = Get-CimInstance Win32_OperatingSystem
$gpuInfo = (Get-CimInstance Win32_VideoController | ForEach-Object { "$($_.Name) [$($_.DriverVersion)]" }) -join '; '
Alert 'INFO' '' ('Старт монитора. Загрузка Windows: {0:yyyy-MM-dd HH:mm:ss}. Видео: {1}' -f $os.LastBootUpTime, $gpuInfo)
Check-PreviousSession
Poll-Dumps -Init

while ($true) {
    $t0 = Get-Date
    try { Sample } catch { Alert 'WARN' 'loop' "Ошибка опроса: $_" 300 }
    try { Poll-Events } catch {}
    try { Poll-Dumps } catch {}
    $left = $Interval - ((Get-Date) - $t0).TotalSeconds
    if ($left -gt 0) { Start-Sleep -Milliseconds ([int]($left * 1000)) }
}
