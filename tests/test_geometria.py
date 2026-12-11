from tekla_mcp import geometria

# Caso real de la prueba de humo (13-nov-2026): TSD fusionó dos vigas de 5 m en 1B8, de 2 vanos.
CONTINUA = {
    "indice": 29, "nombre": "1B8", "inicio": [0, 0, 3000], "fin": [10000, 0, 3000], "longitud": 10000, "seccion": "250x400",
    "vanos": [
        {"vano": 0, "longitud": 5000, "seccion": "250x400", "estado_static": "Pass", "ratio_static": 0.632},
        {"vano": 1, "longitud": 5000, "seccion": "300x500", "estado_static": "Pass", "ratio_static": 0.41},
    ],
}
TRANSVERSAL = {"indice": 6, "nombre": "1B4", "inicio": [0, 0, 3000], "fin": [0, 4500, 3000], "longitud": 4500, "seccion": "250x400"}
PILAR = {"indice": 24, "nombre": "C10", "inicio": [0, 0, 0], "fin": [0, 0, 3000], "longitud": 3000, "seccion": "300x300"}
MIEMBROS = [TRANSVERSAL, PILAR, CONTINUA]


def test_pieza_dentro_del_primer_vano():
    m, vano = geometria.buscar(MIEMBROS, [0, 0, 3000], [5000, 0, 3000])
    assert m["nombre"] == "1B8" and vano["vano"] == 0


def test_pieza_dentro_del_segundo_vano_aunque_vaya_al_reves():
    m, vano = geometria.buscar(MIEMBROS, [10000, 0, 3000], [5000, 0, 3000])
    assert m["nombre"] == "1B8" and vano["seccion"] == "300x500"


def test_no_confunde_viga_con_pilar_ni_transversal():
    assert geometria.buscar(MIEMBROS, [0, 0, 0], [0, 0, 3000])[0]["nombre"] == "C10"
    assert geometria.buscar(MIEMBROS, [0, 0, 3000], [0, 4500, 3000])[0]["nombre"] == "1B4"


def test_tolerancia_y_fuera_de_linea():
    assert geometria.buscar(MIEMBROS, [0, 30, 3000], [5000, 30, 3000]) is not None
    assert geometria.buscar(MIEMBROS, [0, 500, 3000], [5000, 500, 3000]) is None
    assert geometria.buscar(MIEMBROS, [9000, 0, 3000], [12000, 0, 3000]) is None


def test_prefiere_el_miembro_mas_corto_que_la_contiene():
    corta = {**CONTINUA, "indice": 3, "nombre": "1B1", "fin": [5000, 0, 3000], "longitud": 5000, "vanos": None}
    m, vano = geometria.buscar([CONTINUA, corta], [0, 0, 3000], [5000, 0, 3000])
    assert m["nombre"] == "1B1" and vano is None


def test_contiene_da_el_punto_medio():
    assert geometria.contiene(CONTINUA, [5000, 0, 3000], [10000, 0, 3000]) == 7500


# --- vigas que sobresalen de sus apoyos (balcón de la casa de prueba) ------------------------------------------------------
def _viga(i, a, b, perfil="500*300"):
    return {"id": i, "tipo": "viga", "perfil": perfil, "inicio": [*a, 3000.0], "fin": [*b, 3000.0]}


def _pilar(i, x, y):
    return {"id": i, "tipo": "pilar", "perfil": "400*400", "inicio": [x, y, 0.0], "fin": [x, y, 3000.0]}


BALCON = [
    _pilar(1, 1400, 0), _pilar(2, 5000, 0),
    _viga(10, (0, 0), (10000, 0)),                       # viga de fachada
    _viga(11, (1400, -1400), (1400, 4500)),              # voladizos de 1,4 m que siguen hacia dentro
    _viga(12, (5000, -1400), (5000, 4500)),
    _viga(13, (1250, -1400), (5150, -1400)),             # borde del balcón, hasta la cara exterior de los voladizos
]


def test_recorta_la_viga_que_sobresale_hasta_su_apoyo():
    r = geometria.recortes(BALCON)
    assert set(r) == {13}
    assert r[13]["inicio"] == [1400.0, -1400.0, 3000.0] and r[13]["fin"] == [5000.0, -1400.0, 3000.0]
    assert r[13]["recorte_inicio"] == 150 and r[13]["recorte_fin"] == 150


def test_un_voladizo_de_verdad_no_se_recorta():
    # voladizo de 1,4 m que nace de la fachada y acaba en el aire: más largo que su apoyo
    piezas = [_pilar(1, 0, 0), _pilar(2, 5000, 0), _viga(10, (0, 0), (5000, 0)), _viga(11, (2500, -1400), (2500, 4500))]
    assert geometria.recortes(piezas) == {}


def test_esquina_cerrada_mas_alla_del_pilar():
    # viga alargada 200 mm más allá del pilar de esquina (cara exterior del pilar de 400): se recorta solo ese lado
    piezas = [_pilar(1, 0, 0), _pilar(2, 5000, 0), _viga(10, (-200, 0), (5000, 0))]
    r = geometria.recortes(piezas)
    assert r[10]["recorte_inicio"] == 200 and r[10]["recorte_fin"] == 0
    assert r[10]["inicio"] == [0.0, 0.0, 3000.0]


def test_recortar_segmento():
    assert geometria.recortar([0, 0, 0], [1000, 0, 0], 100, 50) == ([100.0, 0.0, 0.0], [950.0, 0.0, 0.0])
