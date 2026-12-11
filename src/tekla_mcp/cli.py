"""Uso de desarrollo:  python -m tekla_mcp.cli tsd|ts eval fichero.csx   |   python -m tekla_mcp.cli tsd estado '{"a":1}'"""

import json
import sys

from .puente import PuenteError, structures, tsd


def main() -> int:
    quien, cmd = sys.argv[1], sys.argv[2]
    p = tsd if quien == "tsd" else structures
    if cmd == "eval":
        args = {"code": open(sys.argv[3], encoding="utf-8-sig").read()}
    else:
        args = json.loads(sys.argv[3]) if len(sys.argv) > 3 else {}
    try:
        r = p.llamar(cmd, args)
    except PuenteError as exc:
        print("ERROR:", "\n".join(l for l in str(exc).splitlines() if not l.lstrip().startswith("at "))[:1500])
        return 1
    if isinstance(r, dict) and set(r) == {"valor", "salida"}:
        print(r["salida"])
        r = r["valor"]
    print(json.dumps(r, ensure_ascii=False, indent=1) if not isinstance(r, str) else r)
    return 0


if __name__ == "__main__":
    sys.exit(main())
