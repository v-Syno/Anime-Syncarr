# Runs a fresh local-only Jellyfin instance from an unpacked Windows build.
param([Parameter(Mandatory)][string]$Server, [switch]$Catalog, [switch]$Discovery, [switch]$Browser)
$ErrorActionPreference = 'Stop'
$work = Join-Path ([IO.Path]::GetTempPath()) ("AnimeSyncarr-QA-" + [guid]::NewGuid().ToString("N"))
$plugin = Join-Path $work 'plugins/AnimeSyncarr_0.3.0.0'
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
    $index=(Invoke-WebRequest "$base/web/index.html").Content
    if ($index -notlike '*../AnimeSyncarr/Web/ratings.js*') {throw 'Ratings script absent from index'}
    $scriptText=(Invoke-WebRequest "$base/AnimeSyncarr/Web/ratings.js").Content
    if ($scriptText -notlike '*animeSyncarrRateSeason*') {throw 'Script missing'}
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
    $webSeason="AnimeSyncarr/Web/Season/$($seasons[0].Id)"
    $before=Invoke-TestRequest $webSeason
    if (!$before.Enabled -or $before.Season.Complete -or !$before.Prompts.Episodes -or !$before.Prompts.Seasons) {throw 'Incorrect incomplete season response'}
    $early=Invoke-WebRequest "$base/AnimeSyncarr/Web/Rate" -Headers $headers -Method Post -ContentType application/json -Body (@{Key=$t.Key; Episode=0;Score=8} | ConvertTo-Json) -SkipHttpErrorCheck
    if ($early.StatusCode -ne 400) {throw 'Premature rating accepted'}
    $null=Invoke-TestRequest Sessions/Playing $play
    $now=Invoke-TestRequest 'AnimeSyncarr/Web/Playing'
    if (!$now.CanFinish -or $now.Targets[0].Episode -ne 2 -or $now.Season.Complete) {throw "Web playback mismatch $($now|ConvertTo-Json -Depth 4)"}
    $play.PositionTicks=[long]($eps[1].RunTimeTicks * 0.86)
    $null=Invoke-TestRequest Sessions/Playing/Progress $play
    $t=(Invoke-TestRequest AnimeSyncarr).Titles[0]
    if (!$t.Finished -or $t.Progress -ne 3) {throw "Live progress failed $($t | ConvertTo-Json)"}
    $null=Invoke-TestRequest Sessions/Playing/Stopped $play
    if (!(Invoke-TestRequest $webSeason).Season.Complete) {throw 'Web season incomplete'}
    $null=Invoke-TestRequest AnimeSyncarr/Web/Rate @{Key=$t.Key;Episode=0;Score=9}
    $null=Invoke-TestRequest AnimeSyncarr/Web/Rate @{Key=$t.Key;Episode=2;Score=6}
    if ((Invoke-TestRequest AnimeSyncarr).Titles[0].Ratings.'2' -ne 6) {throw 'Episode web score missing'}
    $null=Invoke-TestRequest AnimeSyncarr/Settings @{User=$login.User.Id;Threshold=85;Live=$false;Prompts=@{Episodes=$false;Seasons=$true;BeforeOutro=$true}}
    $options=(Invoke-TestRequest $webSeason).Prompts
    if ($options.Episodes -or !$options.Seasons -or !$options.BeforeOutro) {throw 'Prompt option persistence failed'}
    $null=Invoke-TestRequest AnimeSyncarr/Settings @{User=$login.User.Id;Threshold=85;Live=$false;Prompts=@{Episodes=$true;Seasons=$true;BeforeOutro=$false}}
    Write-Output 'PASS ratings client, gap protection, signed-in device, both scores and prompt settings'
    $null=Invoke-TestRequest "AnimeSyncarr/Rescan/$($t.Key)" @{}
    $t=(Invoke-TestRequest AnimeSyncarr).Titles[0]
    if (!$t.Finished -or $t.Progress -ne 3) {throw 'Rescan lost threshold progress'}
    if ($t.Score -ne 9 -or $t.Ratings.'3' -ne 7) {throw 'Score mismatch'}
    Write-Output 'PASS history import, manual tick, gap, live playback, finish and both ratings'
    if ($Discovery) {
        $disc=Invoke-TestRequest 'AnimeSyncarr/Discovery'
        $lib=($disc.Libraries | Where-Object Name -eq Test).Id
        if (!$lib) {throw 'Test library missing from discovery list'}
        $scan=@{User=$login.User.Id;Library=$lib;Automatic=$true;Import=$true}
        $null=Invoke-TestRequest 'AnimeSyncarr/Discovery' $scan
        function Wait-Scan {
            for ($n=0;$n -lt 90;$n++) {
                Start-Sleep -Seconds 1
                $report=(Invoke-TestRequest 'AnimeSyncarr/Discovery').Report
                if ($report -and !$report.Busy) {return $report}
            }
            throw 'Discovery timed out'
        }
        $report=Wait-Scan
        Write-Output $report.Message
        if ((Invoke-TestRequest AnimeSyncarr).Titles.Count -ne 1) {throw 'Existing mapping changed'}
        $extra=Join-Path $work 'shows/Discovery Test/Season 01'
        New-Item -ItemType Directory -Path $extra | Out-Null
        Copy-Item "$seasonDir/Syncarr Test S01E01.mkv" "$extra/Discovery Test S01E01.mkv"
        $null=Invoke-TestRequest Library/Refresh @{}
        for ($n=0;$n -lt 30;$n++) {
            Start-Sleep -Seconds 1
            $shows=(Invoke-TestRequest 'Items?Recursive=true&IncludeItemTypes=Series&Fields=ProviderIds').Items
            $show=$shows | Where-Object Name -eq 'Discovery Test'
            $episode=(Invoke-TestRequest 'Items?Recursive=true&IncludeItemTypes=Episode').Items | Where-Object SeriesName -eq 'Discovery Test'
            if ($show -and $episode) {break}
        }
        if (!$show -or !$episode) {throw 'Discovery sample not indexed'}
        $null=Invoke-TestRequest "UserPlayedItems/$($episode.Id)?userId=$($login.User.Id)" @{}
        $details=Invoke-TestRequest "Items/$($show.Id)?userId=$($login.User.Id)"
        $details | Add-Member -Force -NotePropertyName ProviderIds -NotePropertyValue @{Tvdb='389597'}
        $null=Invoke-TestRequest "Items/$($show.Id)" $details
        # No manual scan request here. Wait for the library event and debounce period.
        for ($n=0;$n -lt 115;$n++) {
            Start-Sleep -Seconds 1
            $state=Invoke-TestRequest 'AnimeSyncarr/Discovery'
            if (!$state.Report.Busy -and $state.Report.Message -like '*2 regular seasons*') {break}
        }
        if ($n -eq 115) {throw "Automatic scan did not finish. $($state.Report.Message)"}
        $report=$state.Report
        Write-Output ($report|ConvertTo-Json -Depth 5 -Compress)
        $matchesFound=(Invoke-TestRequest AnimeSyncarr).Titles | Where-Object Ani -eq 151807
        if ($matchesFound.Mal -ne 52299 -or $matchesFound.Progress -ne 1 -or $matchesFound.Count -ne 12) {throw 'Provider match or watched import failed'}
        $null=Invoke-TestRequest 'AnimeSyncarr/Discovery' $scan
        $report=Wait-Scan
        if ((Invoke-TestRequest AnimeSyncarr).Titles.Count -ne 2) {throw 'Duplicate mapping added'}
        $null=Invoke-TestRequest "AnimeSyncarr/Remove/$($matchesFound.Key)" @{}
        $null=Invoke-TestRequest 'AnimeSyncarr/Discovery' $scan
        $report=Wait-Scan
        if ((Invoke-TestRequest AnimeSyncarr).Titles.Count -ne 1) {throw 'Deleted mapping restored'}
        $abyss=Join-Path $work 'shows/Abyss Test/Season 02'
        New-Item -ItemType Directory -Path $abyss | Out-Null
        Copy-Item "$seasonDir/Syncarr Test S01E01.mkv" "$abyss/Abyss Test S02E01.mkv"
        $null=Invoke-TestRequest Library/Refresh @{}
        for ($n=0;$n -lt 30;$n++) {
            Start-Sleep -Seconds 1
            $episode=(Invoke-TestRequest 'Items?Recursive=true&IncludeItemTypes=Episode').Items | Where-Object SeriesName -eq 'Abyss Test'
            if ($episode) {break}
        }
        if (!$episode) {throw 'Abyss fixture missing'}
        $details=Invoke-TestRequest "Items/$($episode.SeriesId)?userId=$($login.User.Id)"
        $details | Add-Member -Force -NotePropertyName ProviderIds -NotePropertyValue @{Tvdb='326109'}
        $null=Invoke-TestRequest "Items/$($episode.SeriesId)" $details
        $details=Invoke-TestRequest "Items/$($episode.SeasonId)?userId=$($login.User.Id)"
        $details.Name='Made in Abyss: The Golden City of the Scorching Sun'
        $details | Add-Member -Force -NotePropertyName ProviderIds -NotePropertyValue @{MyAnimeList='36862'}
        $null=Invoke-TestRequest "Items/$($episode.SeasonId)" $details
        $null=Invoke-TestRequest 'AnimeSyncarr/Discovery' $scan
        $report=Wait-Scan
        $recovered=(Invoke-TestRequest AnimeSyncarr).Titles | Where-Object Ani -eq 114745
        if ($recovered.Mal -ne 41084 -or $recovered.Count -ne 12) {throw "Movie conflict not resolved. $($report | ConvertTo-Json -Depth 5)"}
        Write-Output 'PASS Made in Abyss season 2 with a conflicting MAL film ID'
        Write-Output 'PASS selected library, TVDB cross-reference, both provider IDs, watched import and rescan protection'
    }
    if ($Browser) {
        # Recreate the synthetic mapping with only E1 missing. Finishing it
        # during real playback must prompt for the season, even out of order.
        $null=Invoke-TestRequest "AnimeSyncarr/Remove/$($t.Key)" @{}
        $null=Invoke-TestRequest AnimeSyncarr/Map @{Season=$seasons[0].Id;First=1;Count=1;Mal=1;Ani=2;Import=$true}
        $partial=Invoke-TestRequest $webSeason
        if ($partial.Season.Complete -or $partial.Season.Parts[0].Watched -ne 1) {throw 'Partial mapping exposed season rating'}
        $null=Invoke-TestRequest "AnimeSyncarr/Remove/$($partial.Season.Parts[0].Key)" @{}
        $null=Invoke-TestRequest AnimeSyncarr/Map @{Season=$seasons[0].Id;First=1;Count=3;Mal=1;Ani=2;Import=$false}
        $null=Invoke-RestMethod "$base/UserPlayedItems/$($eps[0].Id)?userId=$($login.User.Id)" -Method Delete -Headers $headers
        foreach ($i in 1,2) {$null=Invoke-TestRequest "UserPlayedItems/$($eps[$i].Id)?userId=$($login.User.Id)" @{}}
        if ((Invoke-TestRequest $webSeason).Season.Parts[0].Watched -ne 2) {throw 'Browser fixture missing episodes'}
        $env:SYNCARR_QA_PASSWORD=$pw
        try {
            node "$PSScriptRoot/browser.cjs" $base $seasons[0].Id $eps[0].Id
            if ($LASTEXITCODE) {throw 'Browser QA failed'}
            $updated=(Invoke-TestRequest $webSeason).Season.Parts[0]
            if ($updated.Score -ne 9 -or $updated.Ratings.'1' -ne 7) {throw 'Browser scores missing'}
        } finally {Remove-Item Env:SYNCARR_QA_PASSWORD}
    }
    $null=Invoke-TestRequest Users/New @{Name='Viewer';Password=$pw}
    $headers.Authorization=$client
    $limited=Invoke-TestRequest Users/AuthenticateByName @{Username='Viewer';Pw=$pw}
    $headers.Authorization=$client+', Token="'+$limited.AccessToken+'"'
    Assert-Status AnimeSyncarr 403
    if ((Invoke-TestRequest $webSeason).Enabled -or (Invoke-TestRequest 'AnimeSyncarr/Web/Playing').Enabled) {throw 'Other user could read ratings'}
    $foreign=Invoke-WebRequest "$base/AnimeSyncarr/Web/Rate" -Headers $headers -Method Post -ContentType application/json -Body (@{Key=$t.Key;Episode=1;Score=2} | ConvertTo-Json) -SkipHttpErrorCheck
    if ($foreign.StatusCode -ne 403) {throw 'Other user could change scores'}
    Write-Output 'PASS Jellyfin integration'
} catch {
    Get-Content "$work/out.log" -Tail 5
    Get-Content "$work/err.log" -Tail 10
    throw
} finally {
    if (!$proc.HasExited) { Stop-Process -Id $proc.Id -Force }
}
