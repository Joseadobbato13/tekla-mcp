"""Si el puente de TSD conecta mientras TSD aún carga, se queda con el canal roto (error vacío): hay que reiniciarlo."""

import pytest

from tekla_mcp import server
from tekla_mcp.puente import PuenteError


class PuenteTsdFalso:
    """«arrancar» falla con error vacío; «estado» dice cerrado hasta que se reinicia el puente."""

    def __init__(self):
        self.roto = True
        self.reinicios = 0

    def llamar(self, cmd, args=None, timeout=None):
        if cmd == "arrancar":
            raise PuenteError("")
        if cmd == "estado":
            return {"abierto": not self.roto}
        return {"ok": cmd}

    def cerrar(self):
        self.reinicios += 1
        self.roto = False


@pytest.fixture
def falso(monkeypatch):
    p = PuenteTsdFalso()
    monkeypatch.setattr(server, "tsd", p)
    monkeypatch.setattr(server.time, "sleep", lambda s: None)
    return p


def test_arranque_con_canal_roto_reinicia_el_puente(falso, monkeypatch):
    abierto = iter([False, True, True, True])  # antes de arrancar no hay TSD; después sí
    monkeypatch.setattr(server, "_proceso_abierto", lambda imagen: next(abierto))
    r = server.tsd_abrir_app(wait_seconds=30)
    assert r["abierto"] and r["puente_reiniciado"]
    assert falso.reinicios == 1


def test_tsd_abierto_pero_puente_roto(falso, monkeypatch):
    monkeypatch.setattr(server, "_proceso_abierto", lambda imagen: True)
    r = server.tsd_abrir_app(wait_seconds=30)
    assert r["ya_abierto"] and r["puente_reiniciado"]
