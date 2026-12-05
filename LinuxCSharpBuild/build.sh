#!/bin/bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
MANAGED_DIR="${1:-$(realpath "$SCRIPT_DIR/../../Payload/MateEngineX_Data/Managed")}"
REF_DIR="$SCRIPT_DIR/obj/ref-managed"

echo "[1/2] Preparing compile-time reference assemblies from: $MANAGED_DIR"
dotnet run --project "$SCRIPT_DIR/PrepareRefs/PrepareRefs.csproj" -- "$MANAGED_DIR" "$REF_DIR"

echo "[2/2] Building Assembly-CSharp.dll (Release)"
dotnet build "$SCRIPT_DIR/Assembly-CSharp.csproj" -c Release -p:ManagedDir="$MANAGED_DIR"

OUT_DLL="$SCRIPT_DIR/bin/Release/net48/Assembly-CSharp.dll"
OUT_PDB="$SCRIPT_DIR/bin/Release/net48/Assembly-CSharp.pdb"
echo "Built: $OUT_DLL"

if [[ "${2:-}" == "--deploy" ]]; then
    if [[ ! -f "$MANAGED_DIR/Assembly-CSharp.dll.stock.bak" ]]; then
        cp -a "$MANAGED_DIR/Assembly-CSharp.dll" "$MANAGED_DIR/Assembly-CSharp.dll.stock.bak"
        [[ -f "$MANAGED_DIR/Assembly-CSharp.pdb" ]] && cp -a "$MANAGED_DIR/Assembly-CSharp.pdb" "$MANAGED_DIR/Assembly-CSharp.pdb.stock.bak"
        echo "Backed up stock DLL to $MANAGED_DIR/Assembly-CSharp.dll.stock.bak"
    fi
    cp -f "$OUT_DLL" "$MANAGED_DIR/Assembly-CSharp.dll"
    [[ -f "$OUT_PDB" ]] && cp -f "$OUT_PDB" "$MANAGED_DIR/Assembly-CSharp.pdb"
    echo "Deployed custom Assembly-CSharp.dll to $MANAGED_DIR"
fi
