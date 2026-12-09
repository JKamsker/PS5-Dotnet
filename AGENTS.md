# PS5-Dotnet: agent notes

.NET 10 (CoreCLR + JIT) ported to the jailbroken PS5 as a payload. Start with `README.md` (decisions, platform facts),
then `port/README.md` (build, deploy, every runtime change, known gaps).

- The runtime source is not in this repo: clone `dotnet/runtime` at `v10.0.16` into `port/runtime` and apply
  `port/patches/dotnet-runtime-v10.0.16-ps5.patch`. After changing `port/runtime`, regenerate the patch
  (`git -C port/runtime add -N . && git -C port/runtime diff > port/patches/dotnet-runtime-v10.0.16-ps5.patch`).
- Build only through `port/dock.sh <script>`. Builds run in the docker volume `ps5-dotnet-work`; never build on a
  Windows bind mount (slow).
- Console rules: talk to the PS5 only on the LAN, never contact Sony/PSN, never send anything to port 9048, and send
  only complete self-built ELFs to elfldr :9021. Payloads end with `_exit`.

## Forge

- Forge: **github** (`api_base`: `https://api.github.com`), repo `JKamsker/PS5-Dotnet` (private).
- Tooling: `gh`.
