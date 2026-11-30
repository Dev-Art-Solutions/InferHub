#!/bin/sh
set -eu

# The .NET 10 Ubuntu images ship CA certificates and Ubuntu's archive keyring.
# Use Canonical's Azure mirror for the amd64 archive and security suites. Keep
# the architecture-specific ports mirror for arm64 and use HTTPS there too.
sed -i \
    -e '/^URIs:/s|http://|https://|g' \
    -e '/^URIs:/s|https://archive\.ubuntu\.com/ubuntu/|https://azure.archive.ubuntu.com/ubuntu/|g' \
    -e '/^URIs:/s|https://security\.ubuntu\.com/ubuntu/|https://azure.archive.ubuntu.com/ubuntu/|g' \
    /etc/apt/sources.list.d/ubuntu.sources

apt-get -o Acquire::Retries=3 -o APT::Update::Error-Mode=any update
apt-get -o Acquire::Retries=3 install -y --no-install-recommends "$@"
rm -rf /var/lib/apt/lists/*
