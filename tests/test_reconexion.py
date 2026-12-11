"""H8: si el puente arrancó antes de que Tekla tuviera modelo, se queda con el canal roto: hay que reiniciarlo."""

import pytest

from tekla_mcp import server
from tekla_mcp.puente import PuenteError


class PuenteFalso:
    """Contesta «sin modelo» hasta que se reinicia (cerrar), como la API de Tekla."""

    def __init__(self):
        self.roto = True
        self.reinicios = 0

    def llamar(self, cmd, args=None, timeout=None):
        if cmd == "estado":
            return {"abierto": True, "conectado": not self.roto}
        if self.roto:
            raise PuenteError("Tekla Structures no está abierto con un modelo (o es otra versión).")
        return {"ok": cmd}

    def cerrar(self):
        self.reinicios += 1
        self.roto = False


@pytest.fixture
def falso(monkeypatch):
    p = PuenteFalso()
    monkeypatch.setattr(server, "structures", p)
    monkeypatch.setattr(server, "_proceso_abierto", lambda imagen: True)
    return p


def test_comando_reinicia_el_puente_y_repite(falso):
    assert server._ts("listar_piezas") == {"ok": "listar_piezas"}
    assert falso.reinicios == 1


def test_estado_reinicia_si_tekla_abierto_pero_no_conectado(falso):
    assert server._structures("estado")["conectado"] is True
    assert falso.reinicios == 1


def test_sin_tekla_abierto_no_reinicia(falso, monkeypatch):
    monkeypatch.setattr(server, "_proceso_abierto", lambda imagen: False)
    with pytest.raises(server.ToolError):
        server._ts("listar_piezas")
    assert falso.reinicios == 0
