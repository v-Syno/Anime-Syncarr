# Runs a fresh local-only Jellyfin instance from an unpacked Windows build.
param([Parameter(Mandatory)][string]$Server, [switch]$Catalog)
$ErrorActionPreference = 'Stop'
$work = Join-Path ([IO.Path]::GetTempPath()) ("AnimeSyncarr-QA-" + [guid]::NewGuid().ToString("N"))
$plugin = Join-Path $work 'plugins/AnimeSyncarr_0.1.3.0'
New-Item -ItemType Directory -Path "$work/config" | Out-Null
if (!$Catalog) {
    New-Item -ItemType Directory -Path $plugin | Out-Null
    Copy-Item "$PSScriptRoot/../AnimeSyncarr/bin/Release/net10.0/AnimeSyncarr.dll" $plugin
}
$port = Get-Random -Minimum 35100 -Maximum 46000
$base = "http://127.0.0.1:$port"
Set-Content "$work/config/network.xml" "<NetworkConfiguration><InternalHttpPort>$port</InternalHttpPort><AutoDiscovery>false</AutoDiscovery><EnableRemoteAccess>false</EnableRemoteAccess><LocalNetworkAddresses><string>127.0.0.1</string></LocalNetworkAddresses></NetworkConfiguration>"
function Start-TestServer {
    Start-Process "$Server/jellyfin.exe" -ArgumentList "--datadir `"$work`" --configdir `"$work/config`" --webdir `"$Server/jellyfin-web`" --ffmpeg `"$Server/ffmpeg.exe`"" -PassThru -WindowStyle Hidden -WorkingDirectory $Server -RedirectStandardOutput "$work/out.log" -RedirectStandardError "$work/err.log"
}
$proc = Start-TestServer
$client = 'MediaBrowser Client="QA", Device="QA", DeviceId="AnimeSyncarrQA", Version="1"'
$headers = @{Authorization=$client}
function Invoke-TestRequest($path, $payload=$null) {
    if ($null -eq $payload) { return Invoke-RestMethod "$base/$path" -Headers $headers -TimeoutSec 15 }
    Invoke-RestMethod "$base/$path" -Method Post -Body ($payload | ConvertTo-Json -Depth 10) -ContentType application/json -Headers $headers -TimeoutSec 20
}
function Assert-Status($path,$expected) {
    $r=Invoke-WebRequest "$base/$path" -Headers $headers -SkipHttpErrorCheck
    if ($r.StatusCode -ne $expected) { throw "Expected $expected for $path, got $($r.StatusCode)" }
    Write-Output "$path returned $expected"
}
try {
    Write-Output $work
    for ($i=0; $i -lt 90 -and !$proc.HasExited; $i++) {
        Start-Sleep -Seconds 1
        try { if ((Invoke-TestRequest 'Startup/User').Name) {break} } catch {}
    }
    if ($proc.HasExited -or $i -ge 90) {throw 'Server did not start'}
    Start-Sleep -Seconds 3
    $bound=Get-NetTCPConnection -State Listen -OwningProcess $proc.Id
    if ($bound.LocalAddress -ne '127.0.0.1' -or $bound.LocalPort -ne $port) {throw 'Unexpected listener'}
    $pw=[guid]::NewGuid().ToString("N")+'aB1!'
    $null=Invoke-TestRequest Startup/User @{Name='SyncTest';Password=$pw}
    $null=Invoke-TestRequest Startup/Complete @{}
    if (!$Catalog) {Assert-Status AnimeSyncarr 401}
    $login=Invoke-TestRequest Users/AuthenticateByName @{Username='SyncTest';Pw=$pw}
    $headers.Authorization=$client+', Token="'+$login.AccessToken+'"'
    if ($Catalog) {
        $manifest='https://raw.githubusercontent.com/v-Syno/Anime-Syncarr/main/manifest.json'
        $repo=@{Name='Anime Syncarr';Url=$manifest;Enabled=$true}
        Invoke-RestMethod "$base/Repositories" -Headers $headers -Method Post -ContentType application/json -Body (ConvertTo-Json -InputObject @($repo))
        $null=Invoke-TestRequest 'Packages/Installed/Anime%20Syncarr?assemblyGuid=2dbaf87a-19a9-499d-a18a-31faee35a277' @{}
        $installed=Get-ChildItem "$work/plugins" -Filter AnimeSyncarr.dll -Recurse
        if (!$installed -or (Get-FileHash $installed.FullName).Hash -ne (Get-FileHash "$PSScriptRoot/../AnimeSyncarr/bin/Release/net10.0/AnimeSyncarr.dll").Hash) {
            throw 'Catalog DLL missing or different from the test build'
        }
        Write-Output 'PASS catalog install and DLL verification'
        $null=Invoke-TestRequest 'System/Shutdown' @{}
        if (!$proc.WaitForExit(30000)) {throw 'QA shutdown timed out'}
        $proc=Start-TestServer
        for ($i=0;$i -lt 60 -and !$proc.HasExited;$i++) {
            Start-Sleep -Seconds 1
            try {if ((Invoke-TestRequest 'AnimeSyncarr').Users.Count) {break}} catch {}
        }
        $headers.Authorization=$client
        Assert-Status AnimeSyncarr 401
        $headers.Authorization=$client+', Token="'+$login.AccessToken+'"'
    }
    Assert-Status 'web/ConfigurationPage?name=Anime%20Syncarr' 200
    $status=Invoke-TestRequest AnimeSyncarr
    if (!$status.Users.Count -or $status.Live) {throw 'Unexpected defaults'}
    function Assert-ConnectError($expected) {
        $r=Invoke-WebRequest "$base/AnimeSyncarr/Connect/mal" -Headers $headers -Method Post -ContentType application/json -Body '{"Client":"invalid","Code":"dummy","Verifier":"dummy"}' -SkipHttpErrorCheck
        if (($r.Content | ConvertFrom-Json).AnimeSyncarrError -ne $expected) {throw "Missing connection diagnostic $expected"}
    }
    Assert-ConnectError 'user'
    $null=Invoke-TestRequest AnimeSyncarr/Settings @{User=$status.Users[0].Id;Threshold=81;Live=$true}
    $saved=Invoke-TestRequest AnimeSyncarr
    if ([guid]$saved.User -ne [guid]$login.User.Id -or $saved.Live -or $saved.Threshold -ne 81) {throw 'First save must persist without sending data'}
    Assert-ConnectError 'malInput'
    Write-Output 'PASS admin first save, live protection and MAL prerequisites'
    $null=Invoke-TestRequest AnimeSyncarr/Settings @{User=$login.User.Id;Threshold=85;Live=$false}
    $status=Invoke-TestRequest AnimeSyncarr
    if ([guid]$status.User -ne [guid]$login.User.Id) {throw 'Settings not persisted'}
    Assert-Status 'AnimeSyncarr/Search?q=QA' 200
    $seasonDir="$work/shows/Syncarr Test/Season 01"
    New-Item -ItemType Directory -Path $seasonDir | Out-Null
    & "$Server/ffmpeg.exe" -loglevel error -f lavfi -i color=size=64x64:rate=1:duration=1200 -c:v libx264 -preset ultrafast "$seasonDir/Syncarr Test S01E01.mkv"
    foreach ($n in 2,3) {Copy-Item "$seasonDir/Syncarr Test S01E01.mkv" "$seasonDir/Syncarr Test S01E0$n.mkv"}
    $folder=[uri]::EscapeDataString((Join-Path $work "shows"))
    $opts=@{LibraryOptions=@{EnableRealtimeMonitor=$false;TypeOptions=@('Series','Season','Episode' | ForEach-Object {@{Type=$_;MetadataFetchers=@();ImageFetchers=@()}})}}
    $null=Invoke-TestRequest "Library/VirtualFolders?name=Test&collectionType=tvshows&paths=$folder&refreshLibrary=true" $opts
    Start-Sleep -Seconds 7
    $null=Invoke-TestRequest 'UserViews'
    for ($i=0;$i -lt 15;$i++){
        Start-Sleep -Seconds 1
        $eps=(Invoke-TestRequest "Items?Recursive=true&IncludeItemTypes=Episode&SortBy=IndexNumber&UserId=$($login.User.Id)").Items
        if ($eps.Count -eq 3 -and $eps[0].RunTimeTicks) {break}
    }
    if ($eps.Count -ne 3) {
        Write-Output "Got count $($eps.Count)"
        (Invoke-TestRequest 'Items?Recursive=true').Items | Select-Object Name,Type | Format-Table
        Invoke-TestRequest 'AnimeSyncarr/Search?q=Syncarr'
        throw 'Test library did not load'
    }
    $seasons=Invoke-TestRequest 'AnimeSyncarr/Search?q=Syncarr'
    if (!$seasons.Count) {throw 'Season not found'}
    $null=Invoke-TestRequest "UserPlayedItems/$($eps[0].Id)?userId=$($login.User.Id)" @{}
    $tick=(Invoke-TestRequest AnimeSyncarr).LastTick
    if (!$tick.Watched -or $tick.InRange -or $tick.Episode -ne 1 -or [guid]$tick.Season -ne [guid]$seasons[0].Id) {throw "Missing unmapped tick $($tick|ConvertTo-Json)"}
    $null=Invoke-TestRequest AnimeSyncarr/Map @{Season=$seasons[0].Id;First=1;Count=3;Mal=1;Ani=2;Import=$false}
    $mapped=Invoke-TestRequest AnimeSyncarr
    if (!$mapped.LastTick.InRange -or $mapped.LastTick.Recorded) {throw 'Existing tick should be available for import'}
    $null=Invoke-TestRequest "AnimeSyncarr/Rescan/$($mapped.Titles[0].Key)" @{}
    $rescanned=Invoke-TestRequest AnimeSyncarr
    if (!$rescanned.LastTick.Recorded -or $rescanned.Titles[0].Progress -ne 1) {throw 'Rescan missed watched tick'}
    Write-Output 'PASS unmapped tick, mapping and watched-history recovery'
    $null=Invoke-TestRequest "UserPlayedItems/$($eps[2].Id)?userId=$($login.User.Id)" @{}
    $t=(Invoke-TestRequest AnimeSyncarr).Titles[0]
    if ($t.Seen.Count -ne 2 -or $t.Finished -or $t.Progress -ne 1) {throw "Skipped episode check failed $($t | ConvertTo-Json)"}
    Assert-Status "AnimeSyncarr/Verify/$($t.Key)" 200
    $null=Invoke-TestRequest AnimeSyncarr/Rate @{Key=$t.Key;Episode=3;Score=7}
    $play=@{ItemId=$eps[1].Id;PositionTicks=0;CanSeek=$true;PlayMethod='DirectPlay'}
    $null=Invoke-TestRequest Sessions/Playing $play
    $play.PositionTicks=[long]($eps[1].RunTimeTicks * 0.86)
    $null=Invoke-TestRequest Sessions/Playing/Progress $play
    $t=(Invoke-TestRequest AnimeSyncarr).Titles[0]
    if (!$t.Finished -or $t.Progress -ne 3) {throw "Live progress failed $($t | ConvertTo-Json)"}
    $null=Invoke-TestRequest Sessions/Playing/Stopped $play
    $null=Invoke-TestRequest AnimeSyncarr/Rate @{Key=$t.Key;Episode=0;Score=9}
    $null=Invoke-TestRequest "AnimeSyncarr/Rescan/$($t.Key)" @{}
    $t=(Invoke-TestRequest AnimeSyncarr).Titles[0]
    if (!$t.Finished -or $t.Progress -ne 3) {throw 'Rescan lost threshold progress'}
    if ($t.Score -ne 9 -or $t.Ratings.'3' -ne 7) {throw 'Score mismatch'}
    Write-Output 'PASS history import, manual tick, gap, live playback, finish and both ratings'
    $null=Invoke-TestRequest Users/New @{Name='Viewer';Password=$pw}
    $headers.Authorization=$client
    $limited=Invoke-TestRequest Users/AuthenticateByName @{Username='Viewer';Pw=$pw}
    $headers.Authorization=$client+', Token="'+$limited.AccessToken+'"'
    Assert-Status AnimeSyncarr 403
    Write-Output 'PASS Jellyfin integration'
} catch {
    Get-Content "$work/out.log" -Tail 5
    Get-Content "$work/err.log" -Tail 10
    throw
} finally {
    if (!$proc.HasExited) { Stop-Process -Id $proc.Id -Force }
}
