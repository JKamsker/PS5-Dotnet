#!/bin/bash
# Publishes the sample plugins into <out>/<name>/ (default samples/conformance/out/plugins), each with its own
# .deps.json, the way a plugin is shipped. The app never references them at build time.
#   greeter-v1, greeter-v2   the same plugin at two versions (code swap without touching the app)
#   csharp                   Roslyn script runner (large NuGet dependency tree)
#   text                     GreeterPlugin.Text alone, loaded from a byte array
set -e
here="$(cd "$(dirname "$0")" && pwd)"
out="${1:-$here/../conformance/out/plugins}"
rm -rf "$out"
pub() { dotnet publish "$here/$1" -c Release -o "$out/$2" --nologo -v q "${@:3}"; }
pub GreeterPlugin greeter-v1 -p:PluginVersion=1
pub GreeterPlugin greeter-v2 -p:PluginVersion=2
pub ScriptPlugin csharp
pub GreeterPlugin.Text text
# Leftovers a plugin folder does not need on the console.
find "$out" -name '*.pdb' -delete
ls "$out"/*
