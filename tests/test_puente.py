"""El programa que arranca el puente puede escribir en su salida: esas líneas no son respuestas."""

import io
from types import SimpleNamespace

import pytest

from tekla_mcp.puente import Puente, PuenteNoDisponible


def _puente(monkeypatch, tmp_path, salida):
    p = Puente("tsd", tmp_path / "no_hace_falta.exe")
    proc = SimpleNamespace(stdin=io.StringIO(), stdout=io.StringIO(salida), kill=lambda: None)
    monkeypatch.setattr(p, "_arrancar", lambda: proc)
    return p


def test_salta_los_mensajes_ajenos(monkeypatch, tmp_path):
    p = _puente(monkeypatch, tmp_path, '[12:03:11 INF] Cargando\n\n7\n{"id": 99, "ok": true}\n{"id": 1, "ok": true, "result": 5}\n')
    assert p.llamar("estado") == 5


def test_solo_ruido_y_cierre_es_puente_cerrado(monkeypatch, tmp_path):
    with pytest.raises(PuenteNoDisponible, match="sin contestar"):
        _puente(monkeypatch, tmp_path, "ruido\n").llamar("estado")
