"""Correspondencia de perfiles Tekla Structures <-> TSD. No necesita ningún programa abierto."""

import pytest

from tekla_mcp import perfiles


@pytest.mark.parametrize(
    "ts, tsd",
    [
        ("HEA300", "HE 300 A"),
        ("HEB200", "HE 200 B"),
        ("HEAA160", "HE 160 AA"),
        ("HEM240", "HE 240 M"),
        ("IPE300", "IPE 300"),
        ("IPEA220", "IPE 220 A"),
        ("INP200", "IPN 200"),
        ("UNP120", "UPN 120"),
        ("UPN120", "UPN 120"),
        ("HFCHS60.3*3.2", "Euro CHS 60.3x3.2"),
        ("CFRHS100X50X5", "Euro RHS 100x50x5.0"),
        ("HFSHS100*100*5", "Euro SHS 100x100x5.0"),
        ("L80*8", "Euro A 80x80x8"),
        ("HD260*54.1", "HD 260x54.1"),
    ],
)
def test_misma_clave(ts, tsd):
    assert perfiles.canon(ts) == perfiles.canon(tsd)


def test_perfiles_distintos_no_chocan():
    claves = [perfiles.canon(n) for n in ("HEA300", "HEB300", "HEM300", "HEAA300", "IPE300", "IPEA300", "UPN300")]
    assert len(set(claves)) == len(claves)


def test_indice_devuelve_el_nombre_del_catalogo():
    idx = perfiles.indice(["HE 300 A", "IPE 300", "Euro CHS 60.3x3.2"])
    assert idx[perfiles.canon("HEA300")] == "HE 300 A"
    assert idx[perfiles.canon("CFCHS60.3X3.2")] == "Euro CHS 60.3x3.2"


def test_superiores_van_a_mas_pesado():
    assert perfiles.superiores("IPE220A") == ["IPE220"]
    assert perfiles.superiores("IPE220AA") == ["IPE220A", "IPE220"]
    assert perfiles.superiores("HE160AA") == ["HE160A", "HE160B"]
    assert perfiles.superiores("IPE220") == []
    assert perfiles.superiores(perfiles.canon("IPE 360 O")) == ["IPE450"]  # el IPE 400 no llega a cortante
    assert perfiles.superiores(perfiles.canon("IPE 550 O")) == perfiles.superiores("IPE600O") == []  # sin sustituto: se avisa


def test_tubo_mas_grueso():
    cat = perfiles.indice(["HFCHS60.3*3.2", "HFCHS60.3*2.9", "HFCHS60.3*5", "HFCHS76.1*3.2"])
    assert cat[perfiles.tubo_mas_grueso(perfiles.canon("Euro CHS 60.3x2.6"), cat)] == "HFCHS60.3*2.9"
    assert perfiles.tubo_mas_grueso(perfiles.canon("Euro CHS 60.3x8"), cat) is None
    assert perfiles.tubo_mas_grueso("IPE300", cat) is None


def test_materiales():
    assert perfiles.buscar_material("S275JR", ["S235 JR", "S275 JR", "S275"]) == "S275 JR"
    assert perfiles.buscar_material("S355J2G3", ["S355", "S355 J2"]) == "S355"
    assert perfiles.buscar_material("Madera", ["S355"]) is None
    assert perfiles.es_hormigon("C25/30") and not perfiles.es_hormigon("S275JR")


def test_secciones_parametricas():
    assert perfiles.seccion_rectangular("600*400") == (600, 400)
    assert perfiles.seccion_rectangular("250*400") == (250, 400)  # viga plana: no se gira
    assert perfiles.seccion_rectangular_tsd("250x400") == (400, 250)


def test_material_entre_normas():
    usa = ["2500 psi", "3000 psi", "3500 psi", "4000 psi", "4500 psi"]
    assert perfiles.buscar_material("C25/30", usa) == "3500 psi"  # 24,1 MPa: el inmediato inferior
    assert perfiles.buscar_material("C30/37", usa) == "4000 psi"  # 27,6 MPa
    assert perfiles.buscar_material("C12/15", usa) == "2500 psi"  # nada por debajo: el menor
    astm = ["A36-36", "A572-50", "A992-50", "A500B-46"]
    assert perfiles.buscar_material("S275JR", astm) == "A36-36"
    assert perfiles.buscar_material("S355J2", astm) == "A992-50"  # a igual fy, el de perfiles laminados
    assert perfiles.buscar_material("3500 psi", ["C20/25", "C25/30"]) == "C20/25"
    assert perfiles.buscar_material("C25/30", ["C25/30", "C30/37"]) == "C25/30"
    assert perfiles.seccion_rectangular("HEB200") is None
    assert perfiles.espesor_placa("PL150") == 150
    assert perfiles.espesor_placa("200") == 200
