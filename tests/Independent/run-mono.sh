#!/usr/bin/env bash
# Linux Mono with X display (e.g. xvfb-run -a bash run-mono.sh /path/to/Vitals)
set -euo pipefail
src=$(cd "${1:?Pass the Vitals repository root}/src" && pwd)
pkg=$(cd "$(dirname "$0")" && pwd)
tmp=$(mktemp -d)
trap 'rm -rf -- "$tmp"' EXIT
cd "$tmp"
export HOME=$tmp XDG_CONFIG_HOME=$tmp/.config VITALS_TEST_MAP="VitalsAudit_$$_$RANDOM"
touch isolated.flag
python3 - "$src/NativeSensors.cs" <<'PY'
import sys,os,pathlib
src=pathlib.Path(sys.argv[1]).read_text(encoding='utf-8-sig')
name=os.environ['VITALS_TEST_MAP']
for key in [r'Global\HWiNFO_SENS_SM2',r'Global\\HWiNFO_SENS_SM2']:
    src=src.replace(key,name)
if name not in src or 'HWiNFO_SENS_SM2' in src: raise SystemExit("Unexpected mapping name")
pathlib.Path("NativeSensors.cs").write_text(src.replace('MAHMSharedMemory',name+'_M'))
PY
sources=()
for f in "$src"/*.cs;do [[ ${f##*/} = NativeSensors.cs ]] || sources+=("$f");done
sha256sum "$src/NativeSensors.cs"
mcs -platform:x64 -optimize+ -r:System.Drawing -r:System.Windows.Forms -r:System.Management -r:System.IO.Compression "${sources[@]}" NativeSensors.cs -main:VitalsReview -out:review.exe "$pkg/Audit.cs"
mono review.exe
