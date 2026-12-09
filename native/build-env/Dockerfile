# Build environment for PS5 native probes: ps5-payload-sdk v0.45 (same pin as PsPsPs5's agent).
FROM ubuntu:24.04
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
      clang lld llvm make unzip curl ca-certificates file binutils python3 \
    && rm -rf /var/lib/apt/lists/*
ARG PS5_PAYLOAD_SDK_VERSION=0.45
ARG PS5_PAYLOAD_SDK_SHA256=5fac64093d0e3e69f2584ce7935f24f703f622d9681f1495c85b9f00d1291a2c
RUN curl -fsSL -o /tmp/sdk.zip "https://github.com/ps5-payload-dev/sdk/releases/download/v${PS5_PAYLOAD_SDK_VERSION}/ps5-payload-sdk.zip" \
    && echo "${PS5_PAYLOAD_SDK_SHA256}  /tmp/sdk.zip" | sha256sum -c - \
    && unzip -q /tmp/sdk.zip -d /opt && rm /tmp/sdk.zip
ENV PS5_PAYLOAD_SDK=/opt/ps5-payload-sdk
WORKDIR /src
