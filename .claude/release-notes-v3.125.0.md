# InferHub v3.125.0: tool workers on Windows answer their first request

Phase 164. v3.124's notes recorded a problem that nobody had looked into. Piper and Whisper, run natively on Windows (a
venv and the node's own manifests, not a container), answered nothing for 300 s on their first request, sealed or not.
The answer came only when the node gave up and sent a cancel.

## What was wrong

A worker reads its requests from standard input. The read loop sits in `readline()` on that pipe, and each request runs on
its own thread so a cancel can still reach it (v3.16.2). On Windows, a pending synchronous read on a pipe blocks some
other questions about the same pipe. `GetFileInformationByHandleEx` on the standard input waits until the read returns.
Measured with a Python driver and `faulthandler`: `GetFileType`, `fstat`, `GetFileInformationByHandle`,
`GetConsoleMode` and `PeekNamedPipe` do not wait.

numpy's OpenBLAS is built with mingw, and mingw's runtime asks the standard handles exactly that question while it loads.
Piper and Whisper import numpy on their first request, so that request's thread stopped inside `LoadLibrary`. It stayed
there until the next line arrived on standard input, which was the cancel, 300 s later. The stack dump showed the request
thread in numpy's `multiarray` import and the main thread in `readline()`.

Phases 80 (the reranker) and 84 (`bg_tts`) had hit the same hang. Each time the fix was to move that worker's heavy
imports to startup. Piper and Whisper were left alone because they had never failed. They had never been run natively on
Windows.

## What changed

- **The reference library moves the protocol off the standard input on Windows.** `Worker.run()` reads requests from a
  private, non-inheritable copy of the pipe. File descriptor 0 and the process's standard input handle now point at NUL.
  A library that asks the standard input anything gets an answer at once. A child process the worker starts no longer
  inherits the protocol pipe as its stdin. Both steps are needed: measured, the copy alone or the redirect alone still
  hangs. This fixes every worker built on `python/inferhub_worker/`, including your own. Linux workers are unchanged.
- **Whisper checks a GPU's CUDA runtime when it loads a model.** On a machine whose driver sees a card but has no CUDA 12
  runtime, Linux fails inside `WhisperModel(...)` and the existing CPU fallback takes over. On Windows, CTranslate2 loads
  cuBLAS only on the first encode. So the first request failed naming `cublas64_12.dll` and the second one hung inside the
  library until the hub's deadline. Whisper now encodes one second of silence right after loading on CUDA. If that fails,
  it falls back to the CPU and logs why, with a hint to put the CUDA runtime on `PATH`.
- A deployment that changes no config behaves as v3.124.1, except that these requests now get answers.

Zero new `PackageReference`; `InferHub.Shared.csproj` is still empty. No C# changed outside a test.

## Checked live

A coordinator and a node built from source on this Windows box. The node used native Piper and Whisper manifests, a
Python 3.12 venv with the pinned `requirements-tools.txt`, and an RTX 3090 Ti without the CUDA 12 runtime:

- `/v1/audio/speech` with `bg_BG-dimitar-medium`: **1.07 s** for the first request (it hung 300 s before), 0.13 s after.
- `/v1/audio/transcriptions` with `whisper-tiny` on Piper's output and on v3.124's recording: 2.4 s, then 0.3 s, both
  in Bulgarian. The node log shows Whisper's "CUDA is visible but unusable … Falling back to the CPU" line.
- Without the fix, the same driver hung on `import numpy`, `import onnxruntime` and Piper's first request. Standard-library
  extensions (`_ssl`, `_sqlite3`, `_ctypes`, `_decimal`, `pyexpat`, `_lzma`, `_bz2`, `_hashlib`) loaded fine either way.

Tests: `PythonWorkerProtocolTests.ARequestThreadAskingTheStandardInputIsNotHeldByTheReadLoop`. A new `ask-stdin`
behaviour in `python/examples/echo.py` asks the standard input what mingw's runtime asks. With the library change
removed, the test fails on Windows after 15 s. Full suite: 3162 passed, 83 skipped.

## Not established

- **The test only bites on Windows.** CI runs Linux, where it passes either way.
- **Whisper on a card with a working CUDA runtime on Windows** was not run: this box has no CUDA 12 runtime. The silence
  check is one short encode there.
- **The shipped `piper.json` and `whisper.json` manifests are still POSIX-only.** A Windows tool deployment is still your
  own manifests and venv. This release makes that work; it does not ship it.
- The diffusion, rerank and `bg_tts` workers on Windows were not run again. They already imported their heavy libraries
  at startup (80, 84) and now also get the library fix.

## Published image check

The node's `/app` and the Python library and workers (`/opt/inferhub/inferhub_worker`, `/opt/inferhub/tools`) taken from
GHCR's `inferhub-node:*-tools` through the registry API, run natively on this Windows box behind a coordinator, with
manifests pointing at the extracted workers:

- **`3.124.1-tools`** (revision `4a6e5f2`): `/v1/audio/speech` returned **504 after 300 s**; the node log shows Piper's
  cancel and `did not answer within 300s`.
- **`3.125.0-tools`** (revision `fdceb25`): speech **1.03 s**, then 0.14 s; transcription 2.6 s, then 0.34 s, in Bulgarian,
  with Whisper's CPU fallback line in the log.

The images themselves were not run in Docker: their workers run on Linux, where the library change does nothing.
