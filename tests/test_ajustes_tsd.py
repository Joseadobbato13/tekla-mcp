"""Barras ACI en los ajustes de TSD (con un trozo del formato real del archivo)."""

import xml.etree.ElementTree as ET

from tekla_mcp import ajustes_tsd

EU = ajustes_tsd.GRADO_500_EU


def barra(tag, nombre, grado=EU):
    return (f"<{tag}>\n      <ID>af79d343-62d1-4163-929a-ccc03c2da92e</ID>\n      <Name>{nombre}</Name>\n      <Type>Size</Type>\n"
            f"      <GradeID>{grado}</GradeID>\n      <Country>Worldwide</Country>\n    </{tag}>")


XML = f"""<?xml version="1.0" encoding="utf-8"?>
<Settings name="x">
  <ConcreteBeam>
    <Reinforcement><Country>Europe</Country>{barra('MinimumBarSize', '12')}{barra('MaximumBarSize', '12')}{barra('MinimumSideBarSize', '12')}</Reinforcement>
    <LinkSettings>{barra('MinimumBarSize', '12')}{barra('MaximumBarSize', '12')}</LinkSettings>
  </ConcreteBeam>
  <ConcreteColumn>
    <ReinforcementLayout><Country>Europe</Country>{barra('VerticalBarsMinimumBarSize', '12')}{barra('VerticalBarsMaximumBarSize', '12')}</ReinforcementLayout>
  </ConcreteColumn>
  <SectionDefaults><Country>Europe</Country></SectionDefaults>
  <Otro>{barra('MinimumBarSize', '12', grado='otro-grado')}</Otro>
</Settings>"""


def nombres(xml, ruta):
    return [e.findtext("Name") for e in ET.fromstring(xml).find(ruta)]


def test_rangos_aci_en_vigas_y_pilares():
    nuevo, cambios = ajustes_tsd.barras_aci(XML)
    r = ET.fromstring(nuevo)
    viga = r.find("ConcreteBeam/Reinforcement")
    assert [viga.find(t).findtext("Name") for t in ("MinimumBarSize", "MaximumBarSize", "MinimumSideBarSize")] == ["13", "25", "10"]
    assert [e.findtext("Name") for e in r.find("ConcreteBeam/LinkSettings")] == ["10", "13"]
    pilar = r.find("ConcreteColumn/ReinforcementLayout")
    assert [pilar.find(t).findtext("Name") for t in ("VerticalBarsMinimumBarSize", "VerticalBarsMaximumBarSize")] == ["16", "25"]
    assert all(e.findtext("GradeID") == ajustes_tsd.GRADO_60 for e in viga if e.tag != "Country")
    assert len(cambios) == 7


def test_reajusta_las_gr60_que_tsd_dejo_en_3_y_es_idempotente():
    g60 = ajustes_tsd.GRADO_60
    xml = XML.replace(EU, g60).replace("otro-grado", g60).replace("<Name>12</Name>", "<Name>10</Name>")
    xml = xml.replace("<Otro>", "<DesignOptions>").replace("</Otro>", "</DesignOptions>")
    nuevo, cambios = ajustes_tsd.barras_aci(xml)
    r = ET.fromstring(nuevo)
    assert r.find("ConcreteBeam/Reinforcement/MaximumBarSize").findtext("Name") == "25"
    assert r.find("ConcreteColumn/ReinforcementLayout/VerticalBarsMinimumBarSize").findtext("Name") == "16"
    assert r.find("DesignOptions/MinimumBarSize").findtext("Name") == "10"  # mixtas: no se tocan
    assert len(cambios) == 5  # las #3 que ya eran correctas (estribo mínimo, barra lateral) no cuentan
    otra, cambios2 = ajustes_tsd.barras_aci(nuevo)
    assert otra == nuevo and cambios2 == []


def test_recubrimientos_aci_solo_en_structure_defaults():
    xml = ("<Settings><StructureDefaults>\n    <NominalCoverBeams>30</NominalCoverBeams>\n    <NominalCoverColumns>35</NominalCoverColumns>\n"
           "    <NominalCoverPadBases>40</NominalCoverPadBases>\n  </StructureDefaults>"
           "<ConcreteColumn><NominalCoverBeams>30</NominalCoverBeams></ConcreteColumn></Settings>")
    nuevo, cambios = ajustes_tsd.recubrimientos_aci(xml)
    r = ET.fromstring(nuevo)
    assert [r.findtext(f"StructureDefaults/{t}") for t in ("NominalCoverBeams", "NominalCoverColumns", "NominalCoverPadBases")] == ["40", "40", "75"]
    assert r.findtext("ConcreteColumn/NominalCoverBeams") == "30"  # fuera de StructureDefaults no se toca
    assert len(cambios) == 3 and ajustes_tsd.recubrimientos_aci(nuevo)[1] == []


def test_sin_mallas_solo_en_cimentacion():
    xml = ('<Settings><ConcreteSlab><UseMeshWherePossible>True</UseMeshWherePossible></ConcreteSlab>'
           '<Foundations><ReinforcementLayout>'
           '<Item foundationType="IsolatedPadBase"><A>1</A><UseMeshWherePossible>True</UseMeshWherePossible></Item>'
           '<Item foundationType="Mat"><UseMeshWherePossible>False</UseMeshWherePossible></Item>'
           '</ReinforcementLayout></Foundations></Settings>')
    nuevo, cambios = ajustes_tsd.sin_mallas_cimentacion(xml)
    r = ET.fromstring(nuevo)
    assert r.findtext("Foundations/ReinforcementLayout/Item/UseMeshWherePossible") == "False"
    assert r.findtext("ConcreteSlab/UseMeshWherePossible") == "True"  # losas: no se tocan
    assert cambios == ["Foundations/ReinforcementLayout/IsolatedPadBase/UseMeshWherePossible: True -> False"]
    assert ajustes_tsd.sin_mallas_cimentacion(nuevo)[1] == []


def test_pais_solo_en_bloques_cambiados_y_lo_demas_intacto():
    nuevo, _ = ajustes_tsd.barras_aci(XML)
    r = ET.fromstring(nuevo)
    assert r.findtext("ConcreteBeam/Reinforcement/Country") == "USA"
    assert r.findtext("ConcreteColumn/ReinforcementLayout/Country") == "USA"
    assert r.findtext("SectionDefaults/Country") == "Europe"
    assert r.find("Otro/MinimumBarSize").findtext("GradeID") == "otro-grado"  # otro grado: no se toca
    assert "\n      <Name>13</Name>\n" in nuevo  # conserva el formato


def test_rangos_europeos_con_el_mismo_grado_e_idempotente():
    nuevo, cambios = ajustes_tsd.barras_eurocodigo(XML)
    r = ET.fromstring(nuevo)
    viga = r.find("ConcreteBeam/Reinforcement")
    assert [viga.find(t).findtext("Name") for t in ("MinimumBarSize", "MaximumBarSize", "MinimumSideBarSize")] == ["12", "25", "10"]
    assert [e.findtext("Name") for e in r.find("ConcreteBeam/LinkSettings")] == ["8", "10"]
    pilar = r.find("ConcreteColumn/ReinforcementLayout")
    assert [pilar.find(t).findtext("Name") for t in ("VerticalBarsMinimumBarSize", "VerticalBarsMaximumBarSize")] == ["12", "25"]
    assert all(e.findtext("GradeID") == EU for e in r.iter() if ajustes_tsd._es_barra(e) and e.findtext("GradeID") != "otro-grado")
    assert pilar.find("VerticalBarsMaximumBarSize").findtext("ID") == ajustes_tsd.BARRAS_500_EU["25"]
    assert r.find("Otro/MinimumBarSize").findtext("Name") == "12"     # otro grado: no se toca
    assert r.find("SectionDefaults/Country").text == "Europe"
    assert len(cambios) == 5
    otra, cambios2 = ajustes_tsd.barras_eurocodigo(nuevo)
    assert otra == nuevo and cambios2 == []
