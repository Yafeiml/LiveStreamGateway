# Generation only. x264's B-pyramid emits a reorder bound of two. The Huya
# live SPS declares three; Jellyfin's copy/igndts path latches this parameter
# from the first picture. Change only the allowed bound, retaining actual
# picture order, decoder capacity, PES timestamps and transport packet sizes.
param([Parameter(Mandatory)][string]$Ffmpeg,[Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference='Stop'
foreach($phase in 0..4) {
    $path=Join-Path $Directory "phase-$phase.ts"
    $trace=(& $Ffmpeg -hide_banner -v info -i $path -map 0:v:0 -c copy -bsf:v trace_headers -frames:v 1 -f null - 2>&1 | Out-String)
    if($LASTEXITCODE){throw 'Could not inspect slate SPS'}
    $match=[regex]::Match($trace,'\]\s+(\d+)\s+max_num_reorder_frames\s+(011)\s+= 2\b')
    if(!$match.Success -or $trace -notmatch 'max_dec_frame_buffering\s+\d+\s+= [4-9]\b'){throw 'Unexpected x264 reorder/capacity fields'}
    $stop=[regex]::Match($trace.Substring($match.Index),'\]\s+(\d+)\s+rbsp_stop_one_bit\s+1\b')
    if(!$stop.Success){throw 'Missing SPS trailing bit'}
    $offset=[int]$match.Groups[1].Value
    $stopBit=[int]$stop.Groups[1].Value
    $nalPath=Join-Path $Directory "phase-$phase.sps"
    & $Ffmpeg -hide_banner -v error -y -i $path -map 0:v:0 -c copy -frames:v 1 -bsf:v filter_units=pass_types=7 -f h264 $nalPath
    if($LASTEXITCODE){throw 'Could not extract slate SPS'}
    $annex=[IO.File]::ReadAllBytes($nalPath)
    $lead=0
    while($lead -lt $annex.Length -and $annex[$lead] -eq 0){$lead++}
    if($lead -lt 2 -or $annex[$lead] -ne 1 -or ($annex[$lead+1] -band 31) -ne 7){throw 'Invalid Annex B SPS'}
    [byte[]]$previous=$annex[($lead+1)..($annex.Length-1)]
    $bits=[Text.StringBuilder]::new()
    for($i=0;$i -lt $previous.Length;$i++){
        if($i -ge 2 -and $previous[$i-2] -eq 0 -and $previous[$i-1] -eq 0 -and $previous[$i] -eq 3){continue}
        [void]$bits.Append([Convert]::ToString([int]$previous[$i],2).PadLeft(8,'0'))
    }
    $raw=$bits.ToString()
    if($raw.Substring($offset,3) -cne '011' -or $raw[$stopBit] -ne '1'){throw 'Trace and SPS data disagree'}
    $raw=$raw.Substring(0,$offset)+'00100'+$raw.Substring($offset+3,$stopBit-$offset-2)
    $raw=$raw.PadRight(8*[int][Math]::Ceiling($raw.Length/8),'0')
    $new=[Collections.Generic.List[byte]]::new()
    for($bit=0;$bit -lt $raw.Length;$bit+=8) {
        $next=[Convert]::ToByte($raw.Substring($bit,8),2)
        if($new.Count -ge 2 -and $new[$new.Count-1] -eq 0 -and $new[$new.Count-2] -eq 0 -and $next -le 3){$new.Add(3)}
        $new.Add($next)
    }
    $search=[Convert]::ToHexString($previous)
    $replacement=[Convert]::ToHexString($new.ToArray())
    $transport=[Convert]::ToHexString([IO.File]::ReadAllBytes($path))
    $position=$transport.IndexOf($search,[StringComparison]::Ordinal)
    if($search.Length -ne $replacement.Length -or $position -lt 0 -or ($position % 2) -ne 0 -or $transport.IndexOf($search,$position+1,[StringComparison]::Ordinal) -ge 0){
        throw 'SPS in generated TS is not a single same-length patch'
    }
    [IO.File]::WriteAllBytes($path,[Convert]::FromHexString($transport.Remove($position,$search.Length).Insert($position,$replacement)))
    $verified=(& $Ffmpeg -hide_banner -v info -i $path -map 0:v:0 -c copy -bsf:v trace_headers -frames:v 1 -f null - 2>&1 | Out-String)
    if($LASTEXITCODE -or $verified -notmatch 'max_num_reorder_frames\s+00100\s+= 3\b' -or $verified -notmatch 'max_dec_frame_buffering\s+\d+\s+= [4-9]\b'){
        throw 'Huya-compatible output SPS was not confirmed by FFmpeg'
    }
}
