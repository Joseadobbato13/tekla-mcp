"""La norma la decide el proyecto: ningún documento de TSD se crea sin pedirla ni con otra distinta."""

import json

import pytest

from tekla_mcp import server
from tekla_mcp.server import ToolError


class Falso:
    """TSD falso: «crea» es la norma con la que nacen los documentos; «abierto» la del documento que ya hay."""

    def __init__(self, crea="UnitedStatesAisc", abierto=None):
        self.crea, self.doc, self.cmds = crea, abierto, []

    def __call__(self, cmd, **kw):
        self.cmds.append(cmd)
        if cmd == "nuevo":
            self.doc = self.crea
            return {"norma": self.crea}
        if cmd == "estado":
            return {"abierto": True, "hay_documento": self.doc is not None}
        if cmd == "materiales":
            return {"norma": self.doc, "acero": [], "hormigon": []}
        raise AssertionError(f"no debía llegar a «{cmd}»")


@pytest.fixture
def montar(monkeypatch, tmp_path):
    monkeypatch.delenv("TEKLA_MCP_NORMAS", raising=False)

    def _m(ajuste="UnitedStatesAISC", **kw):
        xml = tmp_path / "ajustes.xml"
        xml.write_text(f"<S><DefaultHeadCode>{ajuste}</DefaultHeadCode></S>", encoding="utf-8")
        f = Falso(**kw)
        monkeypatch.setattr(server, "_ajustes_tsd", lambda: [xml])
        monkeypatch.setattr(server, "_tsd", f)
        monkeypatch.setattr(server, "_ts", lambda *a, **k: {"piezas": []})
        monkeypatch.setattr(server, "_catalogo_tsd", lambda: {})
        return f

    return _m


@pytest.mark.parametrize("norma", ["", "  ", None])
def test_sin_norma_no_crea_y_dice_que_se_pregunte(montar, norma):
    f = montar()
    with pytest.raises(ToolError, match="Pregunta al usuario.*aci, eurocodigo, uk"):
        server.tsd_nuevo(norma)
    assert f.cmds == []


def test_norma_desconocida(montar):
    f = montar()
    with pytest.raises(ToolError, match="no reconocida"):
        server.tsd_nuevo("nbe")
    assert f.cmds == []


def test_crea_con_la_norma_pedida(montar):
    assert montar().__class__ is Falso
    assert server.tsd_nuevo(" ACI ")["norma"] == "UnitedStatesAisc"


def test_tsd_configurado_con_otra_no_crea_nada(montar):
    f = montar()
    with pytest.raises(ToolError, match='No he creado nada.*tsd_norma_por_defecto."eurocodigo".'):
        server.tsd_nuevo("Eurocódigo")
    assert f.cmds == []


def test_avisa_si_el_documento_sale_con_otra_norma(montar):
    montar(ajuste="EuropeEC", crea="UnitedStatesAisc")  # el archivo se cambió con TSD ya abierto
    with pytest.raises(ToolError, match="no lo uses"):
        server.tsd_nuevo("eurocodigo")


def test_pasar_el_modelo_no_mezcla_normas(montar):
    f = montar(abierto="EuropeEc")
    with pytest.raises(ToolError, match="usa EuropeEc y has pedido UnitedStatesAISC"):
        server.tekla_a_tsd("aci", nuevo_documento=False)
    assert "nuevo" not in f.cmds


def test_norma_nueva_desde_json(montar, monkeypatch, tmp_path):
    j = tmp_path / "normas.json"
    j.write_text(json.dumps({"Otra": ["OtroCodigo", "OtroPais"]}), encoding="utf-8")
    montar(ajuste="OtroCodigo", crea="Otrocodigo")
    monkeypatch.setenv("TEKLA_MCP_NORMAS", str(j))
    assert server.tsd_nuevo("otra")["norma"] == "Otrocodigo"
    j.write_text('{"mala": ["solo uno"]}', encoding="utf-8")
    with pytest.raises(ToolError, match="TEKLA_MCP_NORMAS"):
        server.tsd_nuevo("otra")
