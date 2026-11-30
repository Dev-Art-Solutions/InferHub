# InferHub v3.119.1

This patch fixes Docker publishing after the v3.119.0 build timed out reaching
Ubuntu's package mirrors over HTTP.

- Ubuntu-based Docker stages fetch signed package indexes over HTTPS. The amd64
  stages use Canonical's Azure mirror, and arm64 keeps Ubuntu Ports.
- Each image in the publish matrix runs independently. One failed image build
  no longer cancels the others.

[Text job retries](https://inferhub.devart.solutions/#idocs_job_retries)
