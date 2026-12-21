param([string]$Dialog, [string]$Out, [string]$VoiceA, [string]$VoiceB)
# One WAV per line. Desktop voices via System.Speech, OneCore voices (Adam) via WinRT.
Add-Type -AssemblyName System.Speech
Add-Type -AssemblyName System.Runtime.WindowsRuntime
$null = [Windows.Media.SpeechSynthesis.SpeechSynthesizer, Windows.Media.SpeechSynthesis, ContentType = WindowsRuntime]
$null = [Windows.Storage.Streams.DataReader, Windows.Storage.Streams, ContentType = WindowsRuntime]
$asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object { $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1
function Await($op, [Type]$t) { $task = $asTask.MakeGenericMethod($t).Invoke($null, @($op)); $task.Wait(); $task.Result }

New-Item -ItemType Directory -Force $Out | Out-Null
$i = 0
foreach ($line in Get-Content $Dialog -Encoding UTF8) {
  if (-not $line.Trim()) { continue }
  $who, $text = $line -split '\|', 2
  $voice = if ($who -eq 'A') { $VoiceA } else { $VoiceB }
  $file = Join-Path $Out ('{0:D3}{1}.wav' -f $i, $who)
  if ($voice -like 'onecore:*') {
    $s = New-Object Windows.Media.SpeechSynthesis.SpeechSynthesizer
    $s.Voice = [Windows.Media.SpeechSynthesis.SpeechSynthesizer]::AllVoices | Where-Object { $_.DisplayName -like "*$($voice.Substring(8))*" } | Select-Object -First 1
    $stream = Await ($s.SynthesizeTextToStreamAsync($text)) ([Windows.Media.SpeechSynthesis.SpeechSynthesisStream])
    $reader = New-Object Windows.Storage.Streams.DataReader($stream.GetInputStreamAt(0))
    $n = Await ($reader.LoadAsync([uint32]$stream.Size)) ([uint32])
    $bytes = New-Object byte[] $n; $reader.ReadBytes($bytes)
    [IO.File]::WriteAllBytes($file, $bytes)
  } else {
    $s = New-Object System.Speech.Synthesis.SpeechSynthesizer
    $s.SelectVoice($voice); $s.SetOutputToWaveFile($file); $s.Speak($text); $s.Dispose()
  }
  $i++
}
"$i lines"
