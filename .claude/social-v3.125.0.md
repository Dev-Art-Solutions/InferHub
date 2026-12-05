# v3.125.0 — social copy

Blog: https://blog.devart.solutions/blog/inferhub-3-125-tool-workers-on-windows

## Facebook

InferHub 3.125: speech-to-text and text-to-speech tools run natively on Windows now answer their first request in about a second. Before, it took five minutes and then failed.

The cause was in the library every InferHub tool shares, so the fix reaches every tool built on it, including ones you wrote yourself. Whisper also checks the graphics card when it loads a model, and uses the processor if the card's libraries are missing.

https://blog.devart.solutions/blog/inferhub-3-125-tool-workers-on-windows

## X

InferHub 3.125: speech tools run natively on Windows answer their first request in about a second, instead of waiting five minutes and failing. The fix is in the library every InferHub tool shares.

https://blog.devart.solutions/blog/inferhub-3-125-tool-workers-on-windows
