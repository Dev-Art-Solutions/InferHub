# v3.141.0 — social copy

Blog: https://blog.devart.solutions/blog/inferhub-3-141-names-stay-home

## Facebook

InferHub 3.141: names stay on your own machines.

InferHub can send requests to other people's machines, if you agree to it. Until now such a machine read the request exactly as you wrote it. Now one header turns names, email addresses, phone numbers, IBANs, card numbers and amounts into placeholders before the request leaves. The other machine sees "NAME_1 owes AMOUNT_1 to NAME_2". You read the answer with the real values back, streamed answers included.

You can list your own words, and the operator can let a model on their own machine look for more names first. If that model cannot run, the request is not sent.

We recorded what each machine was sent: none of the test values reached a stranger's machine. But it only replaces what it recognises. In our test the finder model missed one person's name, and the topic of a request is always visible.

https://blog.devart.solutions/blog/inferhub-3-141-names-stay-home

## X

InferHub 3.141: names, emails, IBANs and amounts become placeholders before a request goes to a stranger's machine, and come back in the answer. It replaces what it recognises; the topic stays visible, and our finder model missed one name.

https://blog.devart.solutions/blog/inferhub-3-141-names-stay-home
