# Speech-to-text benchmarks

Measured on the server FairPoint runs on today: a Raspberry Pi 5 (4 × Cortex-A76, 8 GB, Debian 13, arm64), CPU only.
Scripts and dialogue texts are in `stt/bench/`, so the runs can be repeated on other hardware or recordings.

## The recordings

No consented real argument was available yet, so both recordings are synthetic: two scripted arguments read by
Windows text-to-speech, one line per turn with a 0.45 s pause between turns.

| | Length | Turns | Voices |
|---|---|---|---|
| Polish (`dialog-pl.txt`) | 4.2 min | 38 | Paulina (female) and Adam (male) |
| English (`dialog-en.txt`) | 2.7 min | 28 | Zira, and Zira pitched down by 18% for the second person |

Because the exact words and turn times are known, accuracy is measured instead of judged by ear.
Synthetic speech is clean and evenly paced, so real recordings will score worse on both counts, mostly on
diarization: real partners talk over each other, and two similar voices are harder to tell apart than two
synthetic ones. **Repeat both runs on a real, consented argument before launch** (issue #40 collects that set).

## Whisper model size (`WHISPER_MODEL`)

faster-whisper 1.2.1, int8, 4 threads, `word_timestamps=True`, language auto-detected (correct in every run).
RTF is processing time divided by audio length: under 1 is faster than real time. WER is the share of words wrong
against the script, after lowercasing and removing punctuation.

| Model | RTF Polish | WER Polish | RTF English | WER English | Peak memory | One hour of audio takes |
|---|---|---|---|---|---|---|
| tiny | 0.21 | 10.5% | 0.16 | 1.5% | 0.4 GB | about 13 min |
| **base** | **0.40** | **4.8%** | **0.30** | **0.7%** | **0.5 GB** | **about 24 min** |
| small | 1.21 | 3.1% | 0.94 | 0.5% | 0.9 GB | about 73 min |
| medium | 3.46 | 1.1% | 2.72 | 0.7% | 2.1 GB | about 3.5 h |
| large-v3-turbo | 3.34 | 0.7% | 2.09 | 0.7% | 2.0 GB | about 3.3 h |

**Choice: `base`.** It is the largest model that stays well under real time on this CPU. `small` halves the
Polish errors left by `base` (3.1% against 4.8%) but takes longer than the recording itself, so one 60-minute
argument would hold the single speech-to-text worker for over an hour while everyone else waits. On a faster
server, re-run `bench.py` and move to `small` if its RTF there is under 0.5.

The server also has `vad_filter` on, which skips silence; the benchmark ran without it, so real recordings
with pauses run a little faster than the table.

## Who spoke when (diarization)

The design asks for exactly two speakers, found once over the whole recording. Candidates had to run on an arm64
CPU without a GPU, PyTorch or gated model downloads, so pyannote and NeMo themselves were out: they need PyTorch,
and pyannote's models need a Hugging Face account that accepted their terms. sherpa-onnx runs the same kind of
pipeline on onnxruntime: pyannote segmentation 3.0 finds the speech, a speaker-embedding model turns each piece into
a voice print, and the prints are clustered into two people. sherpa-onnx 2.0.4, 4 threads.

"Wrong turns" counts script turns whose majority speaker came out wrong (with the two clusters mapped to A and B the
best way round). Speed is the real-time factor on an idle Pi.

| Voice-print model | Polish | English | Polish, similar voices | Polish, phone | RTF |
|---|---|---|---|---|---|
| 3D-Speaker CAM++ (VoxCeleb) | 0/38 | 1/28 | | | 0.82 * |
| 3D-Speaker ERes2Net (Chinese) | 0/38 | 1/28 | | | 2.06 * |
| **NeMo TitaNet small** | **0/38** | **0/28** | **4/38** | **0/38** | **0.21** |
| WeSpeaker CAM++ | 0/38 | 0/28 | 8/38 | 0/38 | 0.22 |

\* Measured while another benchmark used the CPU, so slower than idle; both were already out on accuracy.

The harder variants of the Polish recording: **similar voices** is one voice (Paulina) for both people, the second
pitched down by only 8%; **phone** squeezes the original to an 8 kHz telephone band (300-3400 Hz) and adds hiss.

**Choice: NeMo TitaNet small** (`nemo_en_titanet_small.onnx`): no mistakes on distinct voices and on the phone
version, half the mistakes of WeSpeaker on similar voices, and the fastest. The models are downloaded when the
image is built and checked against their SHA-256 (`stt/Dockerfile`).

Together with Whisper `base`, one hour of audio takes about 37 minutes (RTF 0.40 + 0.21) on the Pi.

### How it fails

- **Similar voices** (two people of the same sex and age): about 1 turn in 10 went to the wrong person in the test.
  The script then retells a line as said by the other partner. The verdict is judged from the same transcript, so a
  mix-up can move points between them.
- **Talking over each other**: each word goes to one speaker only, so overlapping speech is given to whoever the
  segmentation picked for that moment.
- **A third voice** (TV, a child, a phone call on speaker) is forced into one of the two people, since clustering is
  told there are exactly two.
- **One voice only**: when every word lands on one speaker, the argument fails with "We could only make out one
  voice", instead of judging a monologue.

Words that fall in a gap between diarized turns (segmentation drops short pauses) go to the nearest turn
(`SpeakerMerge` in `SpeechToTextClient.cs`). In the end-to-end run below, that put every one of the 38 Polish turns
with the right person.

## End to end

The Polish recording uploaded through the API (`PUT /api/arguments/{id}/upload`) on a desktop CPU, with the real
STT container and Claude: 38 transcript segments for 38 turns, none with the wrong speaker, language detected as
Polish, a sensible script and verdict, and the Claude step cost $0.044 for 4 minutes of speech.


## Running it again

1. On Windows, synthesize the lines (`stt/bench/tts.ps1 -Dialog dialog-pl.txt -Out pl -VoiceA "Microsoft Paulina Desktop" -VoiceB onecore:Adam`)
   and join them (`python build.py pl pl pl`, add `--pitch-b 0.92` or `--phone` for the harder variants). For a real
   recording, write its `<name>.json` reference by hand: `[{"start", "end", "speaker": "A" or "B", "text"}]`.
2. Copy the WAV and JSON files with `bench.py` and `diar.py` to the server, then, in an image with the same packages
   as `stt/Dockerfile`:
   `python /bench/bench.py base` (Whisper, one model per run) and
   `python /bench/diar.py nemo_en_titanet_small.onnx pl pl-similar` (diarization, models in `/models`).
