"""Correspondencia de nombres de perfil y material entre Tekla Structures y Tekla Structural Designer.

Cada programa llama distinto al mismo perfil (Tekla «HEA300», TSD «HE 300 A»). En vez de una tabla,
los dos nombres se reducen a una clave canónica y se cruzan los catálogos reales de cada lado.
"""

from __future__ import annotations

import re

_NUM = re.compile(r"\d+(?:\.\d+)?")


def _num(txt: str) -> str:
    """'5.0' -> '5', '168.30' -> '168.3'."""
    v = float(txt)
    return str(int(v)) if v == int(v) else repr(round(v, 3))


def canon(nombre: str) -> str:
    """Clave común de un perfil, venga de Tekla Structures o de TSD."""
    s = re.sub(r"\s+", "", (nombre or "").upper()).replace("*", "X")
    if s.startswith("EURO"):
        s = s[4:]
    s = _NUM.sub(lambda m: _num(m.group()), s)

    m = re.fullmatch(r"HE(AA|A|B|C|M)(\d+)", s) or None
    if m:
        return f"HE{m.group(2)}{m.group(1)}"
    m = re.fullmatch(r"HE(\d+)(AA|A|B|C|M)", s)
    if m:
        return f"HE{m.group(1)}{m.group(2)}"
    m = re.fullmatch(r"IPE(AA|A|O|R|V)(\d+)", s)
    if m:
        return f"IPE{m.group(2)}{m.group(1)}"
    m = re.fullmatch(r"(?:INP|IPN)(\d+)", s)
    if m:
        return f"IPN{m.group(1)}"
    m = re.fullmatch(r"(?:UNP|UPN)(\d+)", s)
    if m:
        return f"UPN{m.group(1)}"
    # Tubos: Tekla HFRHS/CFRHS/RHS/SHS..., TSD «Euro RHS/SHS/CHS».
    m = re.fullmatch(r"(?:HF|CF)?(RHS|SHS)([\d.]+)X([\d.]+)(?:X([\d.]+))?", s)
    if m:
        a, b, t = m.group(2), m.group(3), m.group(4)
        if t is None:  # SHS100X5 = cuadrado 100x100x5
            a, b, t = a, a, b
        return f"RHS{a}X{b}X{t}"
    m = re.fullmatch(r"(?:HF|CF)?CHS([\d.]+)X([\d.]+)", s)
    if m:
        return f"CHS{m.group(1)}X{m.group(2)}"
    # Angulares: Tekla L80X8 / L100X50X8, TSD «Euro A 80x80x8» / «Euro UA 100x50x8».
    m = re.fullmatch(r"(?:L|A|EA|UA)([\d.]+)X([\d.]+)(?:X([\d.]+))?", s)
    if m:
        a, b, t = m.group(1), m.group(2), m.group(3)
        if t is None:
            a, b, t = a, a, b
        return f"L{a}X{b}X{t}"
    return s


# IPE O -> primer IPE normal que lo iguala en todo (área, inercias, áreas a cortante y módulo a flexión), según el catálogo
# de TSD. No basta el canto siguiente: un IPE 400 tiene un 4 % menos de área a cortante que un IPE 360 O en una dirección.
_IPE_O = {180: 200, 200: 220, 220: 240, 240: 270, 270: 330, 300: 360, 330: 400, 360: 450, 400: 500, 450: 550, 500: 600}


def superiores(clave: str) -> list[str]:
    """Claves de las variantes inmediatamente más pesadas de la misma serie, por si el catálogo destino no tiene la ligera
    (IPE220A -> IPE220; HE160AA -> HE160A -> HE160B) o, para los IPE O, el IPE normal que los cubre (IPE360O -> IPE450). Ir a más pesado es quedar del lado seguro."""
    m = re.fullmatch(r"IPE(\d+)(AA|A)", clave)
    if m:
        return ([f"IPE{m.group(1)}A"] if m.group(2) == "AA" else []) + [f"IPE{m.group(1)}"]
    m = re.fullmatch(r"HE(\d+)(AA|A)", clave)
    if m:
        return ([f"HE{m.group(1)}A"] if m.group(2) == "AA" else []) + [f"HE{m.group(1)}B"]
    m = re.fullmatch(r"IPE(\d+)O", clave)
    if m and int(m.group(1)) in _IPE_O:
        return [f"IPE{_IPE_O[int(m.group(1))]}"]
    return []


def tubo_mas_grueso(clave: str, catalogo: dict[str, str]) -> str | None:
    """Para un tubo que no está en el catálogo destino: mismo contorno con la pared inmediatamente más gruesa."""
    m = re.fullmatch(r"(CHS[\d.]+X|RHS[\d.]+X[\d.]+X)([\d.]+)", clave)
    if not m:
        return None
    mejores = []
    for k in catalogo:
        if k.startswith(m.group(1)):
            try:
                t = float(k[len(m.group(1)):])
            except ValueError:
                continue
            if t > float(m.group(2)):
                mejores.append((t, k))
    return min(mejores)[1] if mejores else None


def indice(nombres: list[str]) -> dict[str, str]:
    """clave canónica -> nombre real del catálogo (gana el primero)."""
    idx: dict[str, str] = {}
    for n in nombres:
        idx.setdefault(canon(n), n)
    return idx


def canon_material(nombre: str) -> str:
    return re.sub(r"\s+", "", (nombre or "").upper())


_PSI_MPA = 0.00689476
# Preferencia entre aceros ASTM de igual límite elástico: el de perfiles laminados primero.
_PREF_ASTM = ("A992", "A572", "A36", "A529", "A913", "A1085", "A500", "A501", "A53")


def resistencia_mpa(nombre: str) -> tuple[str, float] | None:
    """Resistencia característica en MPa y familia del nombre de un material, en cualquiera de las dos normas:
    «C25/30» -> f'c 25 (hormigón, probeta cilíndrica); «3500 psi» -> 24,1; «S275JR» -> fy 275; «A992-50» -> 344,7."""
    c = canon_material(nombre)
    if m := re.match(r"C(\d{2,3})/\d{2,3}", c):
        return "hormigon", float(m.group(1))
    if m := re.fullmatch(r"(\d+(?:\.\d+)?)PSI", c):
        return "hormigon", float(m.group(1)) * _PSI_MPA
    if m := re.fullmatch(r"(?:FC|F'C)?(\d+(?:\.\d+)?)MPA", c):
        return "hormigon", float(m.group(1))
    if m := re.match(r"S(\d{3})", c):
        return "acero", float(m.group(1))
    if m := re.fullmatch(r"A\d+[A-Z]?-(\d+)", c):
        return "acero", float(m.group(1)) * 1000 * _PSI_MPA
    return None


def buscar_material(nombre: str, catalogo: list[str]) -> str | None:
    """«S275JR» -> «S275 JR»; si no está el grado exacto, el básico («S275»).
    Si el catálogo es de otra norma (TSD con ACI/AISC nombra «3500 psi», «A992-50»), el de resistencia igual o
    inmediatamente inferior, que queda del lado de la seguridad: C25/30 -> 3500 psi (24,1 MPa), S275 -> A36-36."""
    idx = {canon_material(n): n for n in catalogo}
    c = canon_material(nombre)
    if c in idx:
        return idx[c]
    m = re.match(r"(S\d{3}|C\d{2}/\d{2})", c)
    if m and m.group(1) in idx:
        return idx[m.group(1)]
    buscado = resistencia_mpa(nombre)
    if buscado is None:
        return None
    familia, f = buscado
    candidatos = []
    for n in catalogo:
        r = resistencia_mpa(n)
        if r and r[0] == familia:
            pref = next((i for i, p in enumerate(_PREF_ASTM) if canon_material(n).startswith(p)), len(_PREF_ASTM))
            candidatos.append((r[1], pref, n))
    if not candidatos:
        return None
    por_debajo = [x for x in candidatos if x[0] <= f * 1.01]
    if por_debajo:
        tope = max(x[0] for x in por_debajo)
        return min((x for x in por_debajo if x[0] == tope), key=lambda x: x[1])[2]
    return min(candidatos, key=lambda x: (x[0], x[1]))[2]


def es_hormigon(material: str) -> bool:
    return bool(re.match(r"C\d{2}/\d{2}", canon_material(material))) or "CONCRETE" in (material or "").upper()


def seccion_rectangular(perfil: str) -> tuple[float, float] | None:
    """Perfil paramétrico de Tekla «600*400» (canto*ancho, como lo escribe Tekla) -> (canto, ancho) en mm.
    Se respeta el orden: «250*400» es una viga plana de 25 de canto, no una de 40."""
    m = re.fullmatch(r"([\d.]+)[*X]([\d.]+)", re.sub(r"\s+", "", (perfil or "").upper()))
    if not m:
        return None
    return float(m.group(1)), float(m.group(2))


def seccion_rectangular_tsd(seccion: str) -> tuple[float, float] | None:
    """Sección rectangular de TSD «250x400» (ancho x canto, como la nombra TSD) -> (canto, ancho) en mm."""
    r = seccion_rectangular(seccion)
    return (r[1], r[0]) if r else None


def espesor_placa(perfil: str) -> float | None:
    m = re.fullmatch(r"(?:PL)?([\d.]+)", re.sub(r"\s+", "", (perfil or "").upper()))
    return float(m.group(1)) if m else None
