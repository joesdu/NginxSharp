#requires -Version 7.2
param([string]$Nginx = 'nginx.exe', [ValidateRange(1,60)][int]$Seconds = 10, [ValidateRange(1,5)][int]$Rounds = 2, [switch]$SixteenCores)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$workers = 1
$cases = @('ping:16','small.bin:1','small.bin:16','small.bin:64','large.bin:16')
$hostProcess = Get-Process -Id $PID
$originalMask = $hostProcess.ProcessorAffinity
if ($SixteenCores) {
    if (($originalMask.ToInt64() -band 0xffffff) -ne 0xffffff) { throw 'Requires CPU 0-23' }
    $workers = 16
    $cases += 'ping:128','small.bin:128','large.bin:128'
}
$out = (New-Item -Type Directory "$root\artifacts\bench-$(Get-Date -Format yyyyMMdd-HHmmss)").FullName
Expand-Archive "$root\artifacts\nginxsharp-win-x64-aot.zip" "$out\package"
$apps = @{ nginx = (Get-Command $Nginx).Source; AOT = "$out\package\nginxsharp.exe" }
$client = [Net.Http.HttpClient]::new([Net.Http.HttpClientHandler]@{UseProxy=$false;AllowAutoRedirect=$false})
$client.Timeout = [TimeSpan]::FromSeconds(2)
function LoadCase($file,$vus,$time,$save) {
    k6 run --no-usage-report --quiet --address '' -e "PORT=$port" -e "FILE=$file" -u $vus -d "${time}s" "$PSScriptRoot\http.js" > $save
    if ($LASTEXITCODE) { throw "k6 failed: $save" }
}
try {
 foreach ($round in 1..$Rounds) {
    $order = @('nginx','AOT')
    if ($round % 2 -eq 0) { [array]::Reverse($order) }
    foreach ($app in $order) {
        $dir = "$out\$round-$app"
        New-Item -Type Directory "$dir\conf","$dir\logs","$dir\html","$dir\temp" | Out-Null
        [IO.File]::WriteAllText("$dir\html\small.bin", ('x' * 1024))
        [IO.File]::WriteAllText("$dir\html\large.bin", ('x' * 65536))
        $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
        $listener.Start(); $port = $listener.LocalEndpoint.Port; $listener.Stop()
        @"
worker_processes $workers;
events { worker_connections 1024; }
http {
    access_log off;
    gzip off;
    keepalive_timeout 65;
    server {
        listen 127.0.0.1:$port;
        root html;
        location = /ping { return 200 ok; }
    }
}
"@ | Set-Content "$dir\conf\nginx.conf" -Encoding ascii
        $exe = $apps[$app]
        $prefix = $dir.Replace('\','/') + '/'
        $watch = [Diagnostics.Stopwatch]::StartNew()
        try {
            if ($SixteenCores) { $hostProcess.ProcessorAffinity = 0xffff }
            $proc = Start-Process $exe -WorkingDirectory $dir -ArgumentList "-p `"$prefix`"" -PassThru -NoNewWindow -RedirectStandardError "$dir\stderr.txt"
        } finally { $hostProcess.ProcessorAffinity = $originalMask }
        try {
            $url = "http://127.0.0.1:$port"
            while ($true) {
                if ($proc.HasExited -or $watch.Elapsed.TotalSeconds -gt 10) { throw "Not ready: $dir" }
                try { if ($client.GetStringAsync("$url/ping").Result -eq 'ok') { break } } catch {}
                Start-Sleep -Milliseconds 50
            }
            foreach ($kb in 1,64) {
                $file = if ($kb -eq 1) {'small.bin'} else {'large.bin'}
                if ($client.GetStringAsync("$url/$file").Result -cne ('x' * ($kb * 1024))) { throw 'Content mismatch' }
            }
            $ids = @($proc.Id)
            if ($app -eq 'nginx') {
                $worker = Get-CimInstance Win32_Process -Filter "ParentProcessId=$($proc.Id) AND Name='nginx.exe'"
                if (!$worker) { throw 'Missing nginx worker' }
                $ids += $worker.ProcessId
            }
            if ($SixteenCores) {
                if ($app -eq 'nginx' -and $ids.Count -ne 17) { throw "Unexpected process count: $($ids.Count)" }
                foreach ($server in Get-Process -Id $ids) {
                    $server.ProcessorAffinity = 0xffff
                    $server.Refresh()
                    if ($server.ProcessorAffinity -ne 0xffff) { throw 'Affinity mismatch' }
                }
                $hostProcess.ProcessorAffinity = 0xff0000
            }
            foreach ($case in $cases) {
                $file,$vus = $case.Split(':')
                LoadCase $file $vus 2 "$dir\warm.json"
                $save = "$dir\$file-$vus.json"
                $cpu = (Get-Process -Id $ids | Measure-Object CPU -Sum).Sum
                LoadCase $file $vus $Seconds $save
                $ps = Get-Process -Id $ids
                $delta = ($ps | Measure-Object CPU -Sum).Sum - $cpu
                $ps | Select-Object Id,CPU,ProcessorAffinity | Export-Csv "$save.cpu.csv"
                $m = Get-Content $save -Raw | ConvertFrom-Json
                $t = $m.http_req_duration.values
                $req = $m.http_reqs.values
                if (!$req.count) { throw 'No requests' }
                $row = [pscustomobject]@{Round=$round;Server=$app;File=$file;VU=$vus;Requests=$req.count;RPS=[math]::Round($req.rate);AvgMs=$t.avg;MedianMs=$t.med;P95=$t.'p(95)';P99=$t.'p(99)';MaxMs=$t.max;TTFBms=$m.http_req_waiting.values.avg;Failed=$m.http_req_failed.values.rate;MiBps=$m.data_received.values.rate/1MB;CPUus=$delta*1e6/$req.count;Cores=$delta/$Seconds;WorkingMiB=($ps|Measure-Object WorkingSet64 -Sum).Sum/1MB;PrivateMiB=($ps|Measure-Object PrivateMemorySize64 -Sum).Sum/1MB}
                $row | Export-Csv "$out\results.csv" -Append
                "$round $app $case $($row.RPS) req/s"
            }
        } finally {
            $hostProcess.ProcessorAffinity = $originalMask
            if (!$proc.HasExited) {
                if ((Get-Content "$dir\logs\nginx.pid" -ErrorAction SilentlyContinue) -eq $proc.Id) { & $exe -p $prefix -s quit }
                if (!$proc.WaitForExit(5000)) { $proc.Kill($true) }
            }
        }
    }
 }
} finally { $client.Dispose(); Write-Host $out }
