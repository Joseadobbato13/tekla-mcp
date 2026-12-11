"""Pruebas contra los programas reales. Se saltan solas si el programa no está abierto.

OJO: test_tsd_ciclo abre un documento NUEVO en TSD (no toca los demás). Las de Structures son solo de lectura.
"""

import os

import pytest

from tekla_mcp import server as S
from tekla_mcp.puente import PuenteError, PuenteNoDisponible, structures, tsd


def _estado(p):
    try:
        return p.llamar("estado")
    except (PuenteError, PuenteNoDisponible):
        return {}


@pytest.fixture(scope="module")
def ts():
    if not _estado(structures).get("conectado"):
        pytest.skip("Tekla Structures no está abierto con un modelo")
    return structures


@pytest.fixture(scope="module")
def sd():
    # Solo a petición: el ciclo deja como activo un documento nuevo y el trabajo abierto en TSD pasa a segundo plano
    # (y el puente apunta al documento de prueba hasta que se vuelve a abrir el bueno).
    if not os.environ.get("TEKLA_MCP_EN_VIVO_TSD"):
        pytest.skip("prueba de TSD en vivo: poner TEKLA_MCP_EN_VIVO_TSD=1 (abre un documento nuevo y lo deja activo)")
    if not _estado(tsd).get("abierto"):
        pytest.skip("Tekla Structural Designer no está abierto")
    if _estado(tsd).get("norma") not in (None, "Eurocode", "Ec", "EuroCode"):
        pytest.skip("el ciclo usa perfiles europeos (HE 200 B): necesita la norma Eurocódigo por defecto")
    return tsd


def test_ts_estado_y_catalogos(ts):
    e = ts.llamar("estado")
    assert e["version"] and e["carpeta"]
    assert "HEB200" in ts.llamar("perfiles", {"buscar": "HEB2"})["perfiles"]
    assert any(m.startswith("S275") for m in ts.llamar("materiales", {"buscar": "S275"}))


def test_ts_csharp(ts):
    assert ts.llamar("eval", {"code": "return model.GetInfo().ModelName;"}).endswith(".db1")
    with pytest.raises(PuenteError, match="No compila"):
        ts.llamar("eval", {"code": "esto no es C#"})


def test_tsd_ciclo(sd):
    """Pórtico de 6 m con 10 kN/m: las reacciones tienen que sumar 60 kN y el dimensionado tiene que pasar."""
    sd.llamar("nuevo")
    m = [
        {"tipo": "pilar", "inicio": [0, 0, 0], "fin": [0, 0, 3500], "seccion": "HE 200 B", "autodiseno": False},
        {"tipo": "pilar", "inicio": [6000, 0, 0], "fin": [6000, 0, 3500], "seccion": "HE 200 B", "autodiseno": False},
        {"tipo": "viga", "inicio": [0, 0, 3500], "fin": [6000, 0, 3500]},
    ]
    c = sd.llamar("crear_miembros", {"miembros": m})
    assert c["creados"] == 3 and not c["errores"]
    viga = c["miembros"][2]["indice"]
    assert sd.llamar("cargas", {"cargas": [{"caso": "Dead", "tipo": "lineal", "miembro": viga, "valor": 10}]})["creadas"] == 1
    sd.llamar("crear_combinacion", {"nombre": "ELU", "factores": [{"caso": "Dead", "resistencia": 1.35}]})
    r = sd.llamar("calcular", {"diseno": "acero"})
    assert r["diseno"] == "Actual" and r["resumen"]["miembros"] == 3
    assert sd.llamar("reacciones", {"caso": "Dead"})["suma_fz_kN"] == pytest.approx(60, abs=0.5)
    res = {x["nombre"]: x for x in sd.llamar("resultados")["miembros"]}
    assert all(x["seccion"] for x in res.values())


def test_estado_conjunto():
    e = S.tekla_estado()
    assert "structures" in e and "structural_designer" in e
