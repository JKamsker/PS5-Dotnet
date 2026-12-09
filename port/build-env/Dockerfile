# Build environment for the CoreCLR PS5 port: dotnet/runtime build prerequisites (Linux host)
# + ps5-payload-sdk v0.45 for the target. Managed parts are built with the SDK that runtime's
# eng scripts download; native parts are cross-compiled with the PS5 SDK's x86_64-sie-ps5 clang.
FROM ubuntu:24.04
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
      clang lld llvm make cmake ninja-build git curl ca-certificates unzip file binutils python3 \
      libicu-dev libkrb5-dev zlib1g-dev libssl-dev locales rsync xz-utils \
    && rm -rf /var/lib/apt/lists/* && locale-gen en_US.UTF-8
ENV LANG=en_US.UTF-8
ARG PS5_PAYLOAD_SDK_VERSION=0.45
ARG PS5_PAYLOAD_SDK_SHA256=5fac64093d0e3e69f2584ce7935f24f703f622d9681f1495c85b9f00d1291a2c
RUN curl -fsSL -o /tmp/sdk.zip "https://github.com/ps5-payload-dev/sdk/releases/download/v${PS5_PAYLOAD_SDK_VERSION}/ps5-payload-sdk.zip" \
    && echo "${PS5_PAYLOAD_SDK_SHA256}  /tmp/sdk.zip" | sha256sum -c - \
    && unzip -q /tmp/sdk.zip -d /opt && rm /tmp/sdk.zip
ENV PS5_PAYLOAD_SDK=/opt/ps5-payload-sdk
# ICU headers only, without the rest of /usr/include (glibc headers must not leak into the PS5 build).
RUN mkdir -p /opt/ps5-icu/include && cp -r /usr/include/unicode /opt/ps5-icu/include/
ENV PS5_ICU_INCLUDE=/opt/ps5-icu/include
COPY ps5-clang /opt/ps5-wrap/ps5-clang
RUN chmod +x /opt/ps5-wrap/ps5-clang && ln -s ps5-clang /opt/ps5-wrap/ps5-clang++
WORKDIR /work
