"""Barras de armado ACI en el archivo de ajustes de TSD.

La configuración regional («Configuración de España») trae los diámetros de armado del Eurocódigo: mínimo = máximo =
Ø12 en vigas y pilares. Con la norma ACI esa barra no existe y TSD arma todo con #3 (Ø 9,5): las vigas «fallan» porque
no caben más barras y los pilares se quedan cortos. Aquí se cambian por barras ACI grado 60 con un rango razonable.
IDs sacados de `ProgramData\\Tekla\\Structural\\Structural Designer\\Database\\26.0\\Reinforcement.db` (tabla BarSizes).
"""

from __future__ import annotations

import re
import xml.etree.ElementTree as ET

GRADO_60 = "f8821ea9-6ae0-4124-9df4-f5838d51a664"
BARRAS_60 = {  # nombre métrico de TSD -> id (#3 = 10, #4 = 13, #5 = 16, #6 = 19, #7 = 22, #8 = 25)
    "10": "bcdc116b-cf9a-4648-afbf-9354cb8b2ec4",
    "13": "e2a97879-1baa-427a-b3c7-840add95e8bf",
    "16": "f0cbc661-c5c2-4039-9f32-eedc0b007773",
    "19": "877cfde0-7c4a-407c-b458-9267e24a0a74",
    "22": "cf1e32c1-303e-47f7-a0f8-00cf50fc5270",
    "25": "51560db3-bb63-4486-a8cd-6645444130bd",
}
GRADO_500_EU = "c69d7ef7-5722-4151-9a97-f3ef76e1e75c"
_MAS_CERCANA = {"8": "10", "10": "10", "12": "13", "16": "16", "20": "19", "25": "25", "32": "25", "40": "25"}

_BLOQUE = re.compile(
    r"<(?P<tag>\w+)>(?P<a>\s*)<ID>[^<]*</ID>(?P<b>\s*)<Name>[^<]*</Name>(?P<c>\s*)<Type>Size</Type>(?P<d>\s*)"
    r"<GradeID>(?P<g>[^<]*)</GradeID>(?P<e>\s*)<Country>[^<]*</Country>(?P<f>\s*)</(?P=tag)>"
)


def _es_barra(el: ET.Element) -> bool:
    return [c.tag for c in el] == ["ID", "Name", "Type", "GradeID", "Country"] and el.findtext("Type") == "Size"


def _elegir(ruta: list[str], tag: str, actual: str) -> str:
    """Barra ACI (nombre métrico) para un ajuste, según dónde está."""
    sitio = "/".join(ruta)
    if "Link" in tag or "Link" in sitio:
        return "10" if "Minimum" in tag else "13"  # estribos #3 a #4
    if sitio.startswith("ConcreteBeam") and tag == "MinimumBarSize":
        return "13"  # #4
    if sitio.startswith("ConcreteBeam") and tag == "MaximumBarSize":
        return "25"  # #8
    if "SideBar" in tag:
        return "10"
    if sitio.startswith("ConcreteColumn") and "Minimum" in tag:
        return "16"  # #5
    if sitio.startswith("ConcreteColumn") and "Maximum" in tag:
        return "25"
    if "Maximum" in tag:
        return "19"  # losas, muros, cimentación: hasta #6
    return _MAS_CERCANA.get(actual, "13")


# Recubrimientos nominales ACI 318-19 tabla 20.5.1.3.1 (hormigón no expuesto; contra el terreno 75 mm). La configuración
# española trae 30/35/25/30/40/40: con ACI todos los miembros salen con aviso «Concrete Cover» y las zapatas se arman
# con 40 mm contra el terreno.
RECUBRIMIENTOS_ACI = {
    "NominalCoverBeams": 40, "NominalCoverColumns": 40, "NominalCoverWalls": 20,
    "NominalCoverSlabs": 20, "NominalCoverPadBases": 75, "NominalCoverPileCaps": 75,
}


def recubrimientos_aci(xml: str) -> tuple[str, list[str]]:
    """Pone los recubrimientos por defecto de <StructureDefaults> según ACI. Devuelve el XML y la lista de cambios."""
    cambios = []

    def sub(m: re.Match) -> str:
        tag, val = m.group(1), m.group(2)
        nuevo = RECUBRIMIENTOS_ACI[tag]
        if float(val) == nuevo:
            return m.group(0)
        cambios.append(f"StructureDefaults/{tag}: {val} -> {nuevo} mm")
        return f"<{tag}>{nuevo}</{tag}>"

    patron = r"<(" + "|".join(RECUBRIMIENTOS_ACI) + r")>([\d.]+)</\1>"
    bloque = re.search(r"<StructureDefaults>.*?</StructureDefaults>", xml, re.S)
    if not bloque:
        return xml, cambios
    nuevo_bloque = re.sub(patron, sub, bloque.group(0))
    return xml[:bloque.start()] + nuevo_bloque + xml[bloque.end():], cambios


def sin_mallas_cimentacion(xml: str) -> tuple[str, list[str]]:
    """Barras sueltas en zapatas y encepados: <UseMeshWherePossible>True</...> -> False dentro de
    <Foundations><ReinforcementLayout>. Con True TSD arma la cara inferior con malla electrosoldada (MD130 c/100...),
    que en obra no se usa en cimentaciones y que con ACI viene en alambre corrugado de tamaños americanos."""
    cambios = []
    bloque = re.search(r"<Foundations>.*?<ReinforcementLayout>.*?</ReinforcementLayout>", xml, re.S)
    if not bloque:
        return xml, cambios

    def sub(m: re.Match) -> str:
        cambios.append(f"Foundations/ReinforcementLayout/{m.group(1)}/UseMeshWherePossible: True -> False")
        return m.group(0).replace("<UseMeshWherePossible>True</UseMeshWherePossible>", "<UseMeshWherePossible>False</UseMeshWherePossible>")

    nuevo = re.sub(r'<Item foundationType="(\w+)">(?:(?!</Item>).)*?<UseMeshWherePossible>True</UseMeshWherePossible>',
                   sub, bloque.group(0), flags=re.S)
    return xml[:bloque.start()] + nuevo + xml[bloque.end():], cambios


def barras_aci(xml: str) -> tuple[str, list[str]]:
    """Devuelve el XML con las barras europeas (grado 500) cambiadas por ACI grado 60 y la lista de cambios.
    Los bloques que las contienen pasan de <Country>Europe</Country> a USA. Respeta el formato del archivo."""
    raiz = ET.fromstring(xml.lstrip("﻿"))
    padres = {c: p for p in raiz.iter() for c in p}

    def ruta(el: ET.Element) -> list[str]:
        r = []
        while el in padres and padres[el] is not raiz:
            el = padres[el]
            r.append(el.tag)
        return list(reversed(r))

    barras = [el for el in raiz.iter() if _es_barra(el)]
    nuevas: list[str | None] = []
    bloques: set[ET.Element] = set()
    cambios = []
    for el in barras:
        r = ruta(el)
        grado = el.findtext("GradeID")
        # Al cerrar con ACI, TSD ya convierte por su cuenta el grado 500 en Gr. 60, pero todo a #3: también se reajustan.
        # Las de mixtas (DesignOptions) son de acero de chapa y se dejan.
        if grado != GRADO_500_EU and (grado != GRADO_60 or (r and r[0] == "DesignOptions")):
            nuevas.append(None)
            continue
        n = _elegir(r, el.tag, el.findtext("Name") or "")
        if grado == GRADO_60 and n == el.findtext("Name"):
            nuevas.append(None)  # ya está bien: no cuenta como cambio
            continue
        nuevas.append(n)
        bloques.add(padres[el])
        cambios.append(f"{'/'.join(r)}/{el.tag}: {el.findtext('Name')} -> #{ {'10':3,'13':4,'16':5,'19':6,'22':7,'25':8}[n] }")

    it = iter(nuevas)
    contador = {"n": 0}

    def sub(m: re.Match) -> str:
        contador["n"] += 1
        n = next(it)
        if n is None:
            return m.group(0)
        t = m.group("tag")
        return (f"<{t}>{m['a']}<ID>{BARRAS_60[n]}</ID>{m['b']}<Name>{n}</Name>{m['c']}<Type>Size</Type>{m['d']}"
                f"<GradeID>{GRADO_60}</GradeID>{m['e']}<Country>Worldwide</Country>{m['f']}</{t}>")

    nuevo = _BLOQUE.sub(sub, xml)
    if contador["n"] != len(barras):
        raise ValueError(f"El archivo no tiene el formato esperado ({contador['n']} bloques de barra frente a {len(barras)}).")

    # <Country>Europe</Country> hijos directos de los bloques cambiados, en orden de documento.
    marcar = [p in bloques for p in (padres[c] for c in raiz.iter("Country")) ]
    paises = iter(c for c in raiz.iter("Country"))
    flags = iter(zip(marcar, paises))

    def sub_pais(m: re.Match) -> str:
        cambiar, el = next(flags)
        return "<Country>USA</Country>" if cambiar and el.text == "Europe" else m.group(0)

    nuevo = re.sub(r"<Country>[^<]*</Country>", sub_pais, nuevo)
    return nuevo, cambios


# Barras europeas B 500 (grado 500 de la tabla BarSizes de Reinforcement.db).
BARRAS_500_EU = {
    "8": "f4c14782-c846-4446-8f47-1596d220f70e",
    "10": "4523f5aa-43bc-4697-ab31-8fc093015b64",
    "12": "af79d343-62d1-4163-929a-ccc03c2da92e",
    "16": "ea628cef-d789-4b9f-9d80-6b4f62f6167e",
    "20": "26d03e3f-cb76-4541-885b-f60b4708e0d3",
    "25": "e40bf54f-4d02-41b9-97e4-90819c786023",
}


def _elegir_eu(ruta: list[str], tag: str, actual: str) -> str | None:
    """Diámetro europeo para un ajuste (None = no se toca). Rangos de práctica habitual: el mínimo de 12 en barras
    longitudinales de vigas y pilares es el del Código Estructural (Anejo 19, 9.5.2) y el de cercos 8 (≥ φ/4 con Ø25)."""
    sitio = "/".join(ruta)
    if sitio.startswith("DesignOptions"):
        return None                              # mixtas: acero de chapa
    minimo = "Minimum" in tag
    if "Link" in tag or "Link" in sitio or "Containment" in tag:
        return "8" if minimo else "10"
    if "SideBar" in tag:
        return "10"
    if sitio.startswith(("ConcreteBeam", "ConcreteColumn")) or "EndZone" in tag:
        return "12" if minimo else "25"
    if sitio.startswith("ConcreteWall"):
        return ("12" if "Vertical" in tag else "10") if minimo else "20"
    if sitio.startswith("ConcreteSlab"):
        return "10" if minimo else "16"
    if sitio.startswith("Foundations"):
        return actual if minimo else "20"
    if sitio.startswith("PunchingShear"):
        return "8" if minimo else "12"
    return None


def barras_eurocodigo(xml: str) -> tuple[str, list[str]]:
    """La configuración regional de España trae mínimo = máximo = Ø12 en casi todo: TSD arma entonces los pilares con
    24 Ø12 y cercos Ø12. Devuelve el XML con rangos europeos (B 500) y la lista de cambios; respeta el formato."""
    raiz = ET.fromstring(xml.lstrip("\ufeff"))
    padres = {c: p for p in raiz.iter() for c in p}

    def ruta(el: ET.Element) -> list[str]:
        r = []
        while el in padres and padres[el] is not raiz:
            el = padres[el]
            r.append(el.tag)
        return list(reversed(r))

    barras = [el for el in raiz.iter() if _es_barra(el)]
    nuevas: list[str | None] = []
    cambios = []
    for el in barras:
        r, actual = ruta(el), el.findtext("Name") or ""
        n = _elegir_eu(r, el.tag, actual) if el.findtext("GradeID") == GRADO_500_EU else None
        if n is None or n == actual or n not in BARRAS_500_EU:
            nuevas.append(None)
            continue
        nuevas.append(n)
        cambios.append(f"{'/'.join(r)}/{el.tag}: Ø{actual} -> Ø{n}")
    it = iter(nuevas)
    contador = {"n": 0}

    def sub(m: re.Match) -> str:
        contador["n"] += 1
        n = next(it)
        if n is None:
            return m.group(0)
        t = m.group("tag")
        return (f"<{t}>{m['a']}<ID>{BARRAS_500_EU[n]}</ID>{m['b']}<Name>{n}</Name>{m['c']}<Type>Size</Type>{m['d']}"
                f"<GradeID>{m['g']}</GradeID>{m['e']}<Country>Worldwide</Country>{m['f']}</{t}>")

    nuevo = _BLOQUE.sub(sub, xml)
    if contador["n"] != len(barras):
        raise ValueError(f"El archivo no tiene el formato esperado ({contador['n']} bloques de barra frente a {len(barras)}).")
    return nuevo, cambios
