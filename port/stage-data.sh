#!/bin/bash
# Stage the data files a PS5 payload lacks into /out/dotnet (uploaded by `deploy.py data`):
#   zoneinfo/     IANA tz database (TZDIR) - the console has no /usr/share/zoneinfo
#   ssl/cert.pem  Mozilla CA bundle (SSL_CERT_FILE) - the console has no /etc/ssl
#   icu/          ICU data archive (ICU_DATA), from port/thirdparty/icu/build.sh
# Uses Ubuntu's tzdata and ca-certificates packages inside the build container.
set -euo pipefail
export DEBIAN_FRONTEND=noninteractive
if [ ! -d /usr/share/zoneinfo/Europe ] || [ ! -f /etc/ssl/certs/ca-certificates.crt ]; then
    apt-get update -qq >/dev/null
    apt-get install -y -qq --no-install-recommends tzdata ca-certificates >/dev/null
fi
mkdir -p /out/dotnet/ssl
# -L: copy symlinked aliases as files (Windows cannot read symlinks through the mount). posix/ and right/ duplicate the main tree; leap-second variants are not used by .NET.
rsync -aL --delete --exclude /posix --exclude /right /usr/share/zoneinfo/ /out/dotnet/zoneinfo/
cp /etc/ssl/certs/ca-certificates.crt /out/dotnet/ssl/cert.pem
icu_dat=$(ls /work/thirdparty/icu/install/share/icu/*/icudt*.dat 2>/dev/null | head -1 || true)
if [ -n "$icu_dat" ]; then
    mkdir -p /out/dotnet/icu
    rsync -a --delete "$icu_dat" /out/dotnet/icu/
    echo "icu: $(basename "$icu_dat") $(du -h "$icu_dat" | cut -f1)"
else
    echo "icu: no data archive (run port/dock.sh thirdparty/icu/build.sh)"
fi
echo "zoneinfo: $(find /out/dotnet/zoneinfo -type f | wc -l) files, $(du -sh /out/dotnet/zoneinfo | cut -f1)"
echo "ssl/cert.pem: $(grep -c 'BEGIN CERTIFICATE' /out/dotnet/ssl/cert.pem) certificates"
