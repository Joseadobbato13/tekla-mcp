"""Correspondencia geométrica entre piezas de Tekla Structures y miembros de TSD.

TSD fusiona al calcular las vigas colineales en una viga continua de varios vanos (con índice nuevo), así que el
índice guardado en el enlace deja de valer. Aquí se busca el miembro que contiene la pieza y el vano en el que cae.
"""

from __future__ import annotations

import math
from typing import Any, Sequence

TOL_MM = 50.0

Punto = Sequence[float]


def _resta(a: Punto, b: Punto) -> tuple[float, float, float]:
    return (a[0] - b[0], a[1] - b[1], a[2] - b[2])


def _punto(a: Punto, b: Punto) -> float:
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]


def proyeccion(p: Punto, a: Punto, b: Punto) -> tuple[float, float, float]:
    """(distancia a lo largo de a->b en mm, distancia perpendicular a la recta, longitud de a->b)."""
    ab = _resta(b, a)
    largo = math.sqrt(_punto(ab, ab))
    if largo < 1e-9:
        d = _resta(p, a)
        return 0.0, math.sqrt(_punto(d, d)), 0.0
    u = (ab[0] / largo, ab[1] / largo, ab[2] / largo)
    ap = _resta(p, a)
    t = _punto(ap, u)
    perp = _resta(ap, (u[0] * t, u[1] * t, u[2] * t))
    return t, math.sqrt(_punto(perp, perp)), largo


def contiene(miembro: dict[str, Any], inicio: Punto, fin: Punto, tol: float = TOL_MM) -> float | None:
    """Si el segmento inicio-fin está sobre el miembro, la distancia de su punto medio desde el inicio del miembro."""
    a, b = miembro.get("inicio"), miembro.get("fin")
    if not a or not b:
        return None
    t1, d1, largo = proyeccion(inicio, a, b)
    t2, d2, _ = proyeccion(fin, a, b)
    if largo < 1e-9 or d1 > tol or d2 > tol:
        return None
    if min(t1, t2) < -tol or max(t1, t2) > largo + tol:
        return None
    return (t1 + t2) / 2


def vano_en(miembro: dict[str, Any], s: float) -> dict[str, Any] | None:
    """El vano del miembro en el que cae la distancia s (mm desde el inicio); None si el miembro no trae vanos."""
    vanos = miembro.get("vanos") or []
    acum = 0.0
    for v in vanos:
        acum += float(v.get("longitud") or 0)
        if s <= acum + 1e-6:
            return v
    return vanos[-1] if vanos else None


def buscar(miembros: Sequence[dict[str, Any]], inicio: Punto, fin: Punto, tol: float = TOL_MM) -> tuple[dict[str, Any], dict[str, Any] | None] | None:
    """Miembro de TSD que contiene la pieza (el más corto si hay varios) y el vano en que cae su punto medio."""
    mejor: tuple[float, dict[str, Any], float] | None = None
    for m in miembros:
        s = contiene(m, inicio, fin, tol)
        if s is None:
            continue
        largo = float(m.get("longitud") or 0) or proyeccion(m["fin"], m["inicio"], m["fin"])[2]
        if mejor is None or largo < mejor[0]:
            mejor = (largo, m, s)
    if mejor is None:
        return None
    return mejor[1], vano_en(mejor[1], mejor[2])


# --- vigas que sobresalen de sus apoyos -----------------------------------------------------------------------------------
# Es habitual modelar una viga hasta la cara exterior del apoyo (o cruzándolo para cerrar una esquina). En TSD ese tramo
# es un voladizo de extremo libre: el vano no tiene esfuerzos en sus extremos y la comprobación de cortante, que los lee
# allí, ve VEd = 0. Al pasar el modelo se recorta la viga hasta el último apoyo cuando lo que sobresale no pasa del
# tamaño del propio apoyo; un voladizo de verdad (más largo) se respeta.

LIMITE_SIN_SECCION_MM = 300.0     # apoyos de acero: tamaño del apoyo que no se lee del perfil


def _tam_apoyo(pieza: dict[str, Any]) -> float:
    from .perfiles import seccion_rectangular
    r = seccion_rectangular(pieza.get("perfil") or "")
    return max(r) if r else LIMITE_SIN_SECCION_MM


def _horizontal(p: dict[str, Any], tol: float) -> bool:
    return abs(p["inicio"][2] - p["fin"][2]) <= tol and math.dist(p["inicio"][:2], p["fin"][:2]) > tol


def apoyos_de_viga(viga: dict[str, Any], piezas: Sequence[dict[str, Any]], tol: float = 20.0) -> list[tuple[float, float]]:
    """(distancia desde el inicio de la viga en mm, tamaño del apoyo en mm) de los pilares y vigas que la cruzan o la
    reciben a su cota."""
    a, b = viga["inicio"], viga["fin"]
    z = a[2]
    dx, dy = b[0] - a[0], b[1] - a[1]
    lg = math.hypot(dx, dy)
    ux, uy = dx / lg, dy / lg
    out = []
    for p in piezas:
        if p is viga or p.get("id", object()) == viga.get("id", object()):
            continue
        if p.get("tipo") == "pilar":
            z0, z1 = sorted((p["inicio"][2], p["fin"][2]))
            if not (z0 - tol <= z <= z1 + tol) or math.dist(p["inicio"][:2], p["fin"][:2]) > tol:
                continue
            qx, qy = p["inicio"][0] - a[0], p["inicio"][1] - a[1]
            if abs(qx * uy - qy * ux) <= tol:
                out.append((qx * ux + qy * uy, _tam_apoyo(p)))
        elif p.get("tipo") == "viga" and _horizontal(p, tol) and abs(p["inicio"][2] - z) <= tol:
            c, d = p["inicio"], p["fin"]
            ex, ey = d[0] - c[0], d[1] - c[1]
            lp = math.hypot(ex, ey)
            vx, vy = ex / lp, ey / lp
            den = ux * vy - uy * vx
            if abs(den) < 0.1:                     # paralela o colineal: no es apoyo
                continue
            wx, wy = c[0] - a[0], c[1] - a[1]
            t = (wx * vy - wy * vx) / den          # sobre la viga
            s = (wx * uy - wy * ux) / den          # sobre la que cruza
            if -tol <= s <= lp + tol:
                out.append((t, _tam_apoyo(p)))
    return out


def recortes(piezas: Sequence[dict[str, Any]], tol: float = 20.0) -> dict[Any, dict[str, Any]]:
    """Vigas horizontales que sobresalen de su último apoyo sin pasar del tamaño de ese apoyo: {id: {inicio, fin,
    recorte_inicio, recorte_fin}} con los extremos recortados (mm). Las demás no salen."""
    out: dict[Any, dict[str, Any]] = {}
    for v in piezas:
        if v.get("tipo") != "viga" or not _horizontal(v, tol):
            continue
        a, b = v["inicio"], v["fin"]
        lg = math.dist(a[:2], b[:2])
        ap = apoyos_de_viga(v, piezas, tol)
        if not ap:
            continue
        r_ini = r_fin = 0.0
        if not any(abs(t) <= tol for t, _ in ap):
            dentro = [(t, s) for t, s in ap if tol < t < lg - tol]
            if dentro:
                t, s = min(dentro)
                if t <= s + tol:
                    r_ini = t
        if not any(abs(t - lg) <= tol for t, _ in ap):
            dentro = [(t, s) for t, s in ap if tol < t < lg - tol]
            if dentro:
                t, s = max(dentro)
                if lg - t <= s + tol:
                    r_fin = lg - t
        if (r_ini or r_fin) and lg - r_ini - r_fin > 300:
            out[v.get("id")] = {"inicio": recortar(a, b, r_ini, r_fin)[0], "fin": recortar(a, b, r_ini, r_fin)[1],
                                "recorte_inicio": round(r_ini, 1), "recorte_fin": round(r_fin, 1)}
    return out


def recortar(inicio: Punto, fin: Punto, r_ini: float, r_fin: float) -> tuple[list[float], list[float]]:
    """Acorta el segmento r_ini mm por el inicio y r_fin mm por el fin."""
    lg = math.dist(inicio, fin)
    u = [(f - i) / lg for i, f in zip(inicio, fin)]
    return ([round(i + c * r_ini, 1) for i, c in zip(inicio, u)], [round(f - c * r_fin, 1) for f, c in zip(fin, u)])
