# Regenerate a playback slate for one codec.
param(
    [Parameter(Mandatory)] [string] $Ffmpeg,
    [Parameter(Mandatory)] [string] $WorkDirectory,
    [string] $Font = 'Microsoft YaHei',
    [ValidateSet('Avc','Hevc','AvcReorder')] [string] $Codec = 'Avc',
    [string] $Destination,
    [ValidateSet('Retry','Waiting','Waking')] [string] $Slate = 'Retry'
)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Ffmpeg).Path
$work = [IO.Directory]::CreateDirectory($WorkDirectory).FullName
$name = $Slate.ToLowerInvariant()
$fileName = switch ($Codec) { Hevc { "$name-hevc.ts" } AvcReorder { "$name-reorder.ts" } default { "$name.ts" } }
if (!$Destination) { $Destination = Join-Path $PSScriptRoot "../assets/$fileName" }
$destinationPath = [IO.Path]::GetFullPath($Destination)
$events = [Collections.Generic.List[string]]::new()
if ($Slate -in 'Waiting','Waking') {
    $message = if ($Slate -eq 'Waking') { '频道正在唤醒，即将进入直播…' } else { '频道暂未开播，开播后将自动播放' }
    $events.Add("Dialogue: 1,0:00:00.00,0:00:17.07,Default,,0,0,0,,{\an5\pos(960,574)}$message")
    # Four smooth pulses in 1024 frames. Only this fixed 28px lamp changes opacity.
    $pulse = [Text.StringBuilder]::new('\1a&HB8&')
    for ($step = 1; $step -le 64; $step++) {
        $startMs = [int][Math]::Round(($step - 1) * 16 * 1000 / 60)
        $endMs = [int][Math]::Round($step * 16 * 1000 / 60)
        $alpha = '{0:X2}' -f [int][Math]::Round(108 + 76 * [Math]::Cos($step * [Math]::PI / 8))
        [void]$pulse.Append("\t($startMs,$endMs,\1a&H${alpha}&)")
    }
    $events.Add("Dialogue: 0,0:00:00.00,0:00:17.07,Default,,0,0,0,,{\an7\pos(946,467)\1c&HCCE090&$pulse\p1}m 14 0 b 22 0 28 6 28 14 b 28 22 22 28 14 28 b 6 28 0 22 0 14 b 0 6 6 0 14 0")
} else {
    $events.Add('Dialogue: 1,0:00:00.00,0:00:17.07,Default,,0,0,0,,{\an5\pos(960,574)}直播信号暂时中断，正在重试…')
    # Each dot rotates around the same center. The last frame leads into the first.
    for ($i = 0; $i -lt 12; $i++) {
        $angle = 2 * [Math]::PI * $i / 12
        $x = 956 + [int][Math]::Round(32 * [Math]::Cos($angle))
        $y = 477 + [int][Math]::Round(32 * [Math]::Sin($angle))
        $alpha = '{0:X2}' -f (190 - [int][Math]::Round(190 * $i / 11))
        $events.Add("Dialogue: 0,0:00:00.00,0:00:17.07,Default,,0,0,0,,{\an7\pos($x,$y)\org(960,481)\1c&HCFD565&\1a&H${alpha}&\frz0\t(0,17067,\frz-1800)\p1}m 4 0 b 6 0 8 2 8 4 b 8 6 6 8 4 8 b 2 8 0 6 0 4 b 0 2 2 0 4 0")
    }
}

$ass = @"
[Script Info]
ScriptType: v4.00+
PlayResX: 1920
PlayResY: 1080
[V4+ Styles]
Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
Style: Default,$Font,62,&H00F5F6F4,&H00FFFFFF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,0,0,5,0,0,0,1
[Events]
Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
"@
[IO.File]::WriteAllText((Join-Path $work 'retry.ass'), $ass + "`n" + ($events -join "`n"))
Push-Location -LiteralPath $work
try {
    # 1024 video frames at 60 fps and 735 AAC frames at 44.1 kHz share an exact
    # 17.066667-second cycle. Split only on forced IDRs and keep the cycle's timestamps.
    $colorDescription = 'colorprim=bt709:transfer=bt709:colormatrix=bt709'
    $encoder = if ($Codec -eq 'Hevc') {
        # Disable frame reordering so the audio, picture and program clocks all start together.
        '-c:v', 'libx265', '-profile:v', 'main', '-x265-params',
            "bframes=0:open-gop=0:keyint=1024:min-keyint=1:scenecut=0:repeat-headers=1:pools=2:log-level=error:range=limited:$colorDescription"
    } elseif ($Codec -eq 'AvcReorder') {
        # The Huya AVC rendition advertises three reordered pictures. The VUI
        # adjustment below preserves these real B frames and their decode times.
        '-c:v', 'libx264', '-profile:v', 'high', '-threads:v', '2', '-bf', '4', '-g', '1024',
            '-forced-idr', '1', '-x264-params', "b-adapt=0:b-pyramid=normal:scenecut=0:open-gop=0:$colorDescription"
    } else {
        '-c:v', 'libx264', '-profile:v', 'baseline', '-g', '1024', '-keyint_min', '1', '-sc_threshold', '0',
            '-x264-params', $colorDescription
    }
    $arguments = @(
        '-hide_banner', '-loglevel', 'warning', '-y',
        '-f', 'lavfi', '-i', 'color=c=0x606060:s=1920x1080:r=60',
        '-f', 'lavfi', '-i', 'anullsrc=r=44100:cl=stereo',
        '-vf', 'trim=end_frame=1024,ass=retry.ass',
        '-af', 'atrim=end_sample=751616,asetpts=PTS+1024'
    ) + $encoder + @(
        '-pix_fmt', 'yuv420p', '-preset', $(if($Codec -eq 'AvcReorder'){'veryfast'}else{'slow'}),
        '-crf', $(if($Codec -eq 'AvcReorder'){'16'}else{'21'}),
        '-force_key_frames', 'expr:eq(n,205)+eq(n,410)+eq(n,614)+eq(n,819)',
        '-c:a', 'aac', '-b:a', '64k', '-muxdelay', '0',
        '-muxpreload', '0', '-f', 'segment', '-segment_frames', '205,410,614,819',
        '-segment_format', 'mpegts', '-segment_format_options', 'mpegts_copyts=1', 'phase-%d.ts'
    )
    & $exe @arguments
    if ($LASTEXITCODE -ne 0) { throw "FFmpeg exited with code $LASTEXITCODE." }
    if ($Codec -eq 'AvcReorder') {
        & "$PSScriptRoot/Set-SlateReorder.ps1" -Ffmpeg $exe -Directory $work
    }
    for ($phase = 0; $phase -lt 5; $phase++) {
        $outPath = if ($phase -eq 0) { $destinationPath } else {
            [IO.Path]::Combine([IO.Path]::GetDirectoryName($destinationPath),
                [IO.Path]::GetFileNameWithoutExtension($destinationPath) + "-$phase.ts")
        }
        [IO.File]::Copy((Join-Path $work "phase-$phase.ts"), $outPath, $true)
    }
} finally {
    Pop-Location
}
