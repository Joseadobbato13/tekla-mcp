"""Demo de extremo a extremo sin pasar por Claude: un edificio de oficinas de acero de 4 plantas.

Hace lo mismo que harías hablando con Claude, llamando a las herramientas del servidor como funciones de Python:

    1. ts_edificio            modela en Tekla Structures (rejilla, pilares, vigas, losas y arriostramientos)
    2. tekla_a_tsd            pasa el modelo a Tekla Structural Designer con los perfiles equivalentes
    3. tsd_cargas             carga muerta y sobrecarga de uso en todas las losas
    4. tsd_crear_combinacion  ELU (1,35 G + 1,5 Q) y ELS
    5. tsd_calcular           análisis y dimensionado del acero
    6. tekla_tsd_a_structures devuelve los perfiles dimensionados a Structures, con el peso antes y después

Requisitos: Tekla Structures abierto con un modelo VACÍO (la demo añade piezas al modelo abierto) y Tekla Structural
Designer abierto con la norma Eurocódigo (tsd_norma_por_defecto("eurocodigo") con TSD cerrado). TSD abre un
documento nuevo. Nada se guarda: guarda tú en los dos programas si quieres conservarlo.

    .venv\\Scripts\\python.exe examples\\demo_edificio.py [carpeta para las capturas]
"""
from __future__ import annotations

import json
import shutil
import sys
import time
from pathlib import Path

from tekla_mcp import server as S

# Planta de 3 x 3 vanos (8 + 6 + 8 m en X, 7,5 m en Y), 4 plantas de 3,6 m, hueco de escalera en el vano central.
XS = [0, 8000, 14000, 22000]
YS = [0, 7500, 15000, 22500]
ZS = [0, 4200, 7800, 11400, 15000]
HUECO_ESCALERA = [[[8200, 7700], [13800, 7700], [13800, 11000], [8200, 11000]]]

CARGA_MUERTA = 2.0     # kN/m²: solado, falso techo e instalaciones
SOBRECARGA = 3.0       # kN/m²: oficinas (CTE DB-SE-AE, categoría B)


def paso(titulo: str, r: object) -> None:
    print(f"\n== {titulo}")
    print(json.dumps(r, ensure_ascii=False, indent=1, default=str)[:1500])


def captura(fn, destino: Path | None, nombre: str) -> None:
    if destino is None:
        return
    try:
        img = fn()
        destino.mkdir(parents=True, exist_ok=True)
        shutil.copy(img.path, destino / nombre)
        print(f"   captura: {destino / nombre}")
    except Exception as exc:  # la captura no debe tumbar la demo
        print(f"   (sin captura: {exc})")


def main() -> None:
    capturas = Path(sys.argv[1]) if len(sys.argv) > 1 else None
    t0 = time.time()
    try:
        estado = S.tekla_estado()
        paso("Estado", estado)

        paso("1. Modelo en Tekla Structures", S.ts_edificio(
            XS, YS, ZS, perfil_pilar="HEB300", perfil_viga_x="IPE450", perfil_viga_y="IPE360",
            material="S275JR", espesor_losa=200, huecos=HUECO_ESCALERA))
        antes = S.ts_pesos(agrupar="tipo")
        paso("   Peso antes de calcular", antes)
        captura(S.ts_captura, capturas, "1_structures_modelo.png")

        r = S.tekla_a_tsd("eurocodigo", autodiseno=True, base="empotrado")
        paso("2. Modelo pasado a Structural Designer", {k: v for k, v in r.items() if k != "tsd"})

        losas = [i for i in r.get("losas_indices", []) if i is not None]
        cargas = ([{"caso": "Dead", "tipo": "losa", "losa": i, "valor": CARGA_MUERTA} for i in losas]
                  + [{"caso": "Imposed", "tipo": "losa", "losa": i, "valor": SOBRECARGA} for i in losas])
        paso("3. Cargas en las losas", S.tsd_cargas(cargas))

        paso("4. Combinaciones", [
            S.tsd_crear_combinacion("ELU", [{"caso": "Dead", "resistencia": 1.35, "servicio": 1.0},
                                            {"caso": "Imposed", "resistencia": 1.5, "servicio": 1.0}]),
        ])

        calc = S.tsd_calcular(diseno="acero", tipo="gravity")
        paso("5. Análisis y dimensionado", calc)
        captura(S.tsd_captura, capturas, "2_tsd_calculo.png")

        vuelta = S.tekla_tsd_a_structures()
        paso("6. Perfiles dimensionados devueltos a Structures", vuelta)
        captura(S.ts_captura, capturas, "3_structures_dimensionado.png")
        paso("   Peso después", S.ts_pesos(agrupar="tipo"))
    finally:
        S.tsd.cerrar()
        S.structures.cerrar()
    print(f"\nCiclo completo en {time.time() - t0:.0f} s.")


if __name__ == "__main__":
    main()
