"""Servidor MCP de Tekla: Tekla Structures (modelado) + Tekla Structural Designer (cálculo).

    Claude (stdio) -> este proceso -> puente .NET de cada programa (JSON por líneas) -> API del programa abierto

    ts_*    Tekla Structures: rejilla, piezas, losas, huecos, uniones, pesos, IFC, informes.
    tsd_*   Tekla Structural Designer: modelo de cálculo, cargas, análisis, dimensionado, resultados.
    tekla_* Los dos a la vez: pasar el modelo de Structures a TSD, calcular y devolver los perfiles.

Unidades: geometría en mm. Pesos en kg. Cargas en kN, kN/m y kN/m² (positivas hacia abajo las de gravedad).
"""

from __future__ import annotations

import importlib
import json
import os
import re
import subprocess
import time
from pathlib import Path
from typing import Any

from mcp.server.mcpserver import Image, MCPServer
from mcp.server.mcpserver.exceptions import ToolError

from . import __version__, ajustes_tsd, geometria, perfiles
from .puente import Puente, PuenteError, PuenteNoDisponible, structures, tsd

server = MCPServer(
    name="tekla-mcp",
    title="Tekla MCP",
    version=__version__,
    instructions=(
        "Maneja Tekla Structures (ts_*, modelado y detallado) y Tekla Structural Designer (tsd_*, cálculo) abiertos "
        "en este equipo. Empieza por tekla_estado. Geometría siempre en mm; cargas en kN, kN/m y kN/m². "
        "Flujo completo: modela en Structures (ts_edificio o ts_crear_piezas) -> tekla_a_tsd pasa el modelo a TSD -> "
        "tsd_cargas + tsd_crear_combinacion -> tsd_calcular -> tekla_tsd_a_structures devuelve los perfiles "
        "dimensionados. Si tsd_calcular avisa de mecanismo, faltan arriostramientos o empotramientos (tsd_apoyos). "
        "Nada se guarda solo: ts_guardar y tsd_guardar. Para lo que no tenga herramienta: ts_ejecutar_csharp y "
        "tsd_ejecutar_csharp."
    ),
)


def _llamar(p: Puente, cmd: str, timeout: int | None = None, **args: Any) -> Any:
    try:
        return p.llamar(cmd, args, timeout=timeout)
    except PuenteError as exc:
        raise ToolError(str(exc)) from None
    except PuenteNoDisponible as exc:
        raise ToolError(str(exc)) from None


_SIN_MODELO = "no está abierto con un modelo"


def _proceso_abierto(imagen: str) -> bool:
    try:
        out = subprocess.run(
            ["tasklist", "/FI", f"IMAGENAME eq {imagen}", "/NH"],
            capture_output=True, text=True, errors="replace", timeout=15,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        ).stdout
    except (OSError, subprocess.SubprocessError):
        return False
    return imagen.lower() in out.lower()


def _structures(cmd: str, args: dict[str, Any] | None = None) -> Any:
    """Llama al puente de Structures. La API de Tekla deja el canal roto para siempre en el proceso si la primera conexión
    falla (puente arrancado antes de abrir el modelo): si Tekla está abierto y el puente dice que no hay modelo, se
    reinicia el puente y se repite una vez."""
    try:
        r = structures.llamar(cmd, args)
    except PuenteError as exc:
        if _SIN_MODELO not in str(exc) or not _proceso_abierto("TeklaStructures.exe"):
            raise
        structures.cerrar()
        return structures.llamar(cmd, args)
    if cmd == "estado" and isinstance(r, dict) and r.get("abierto") and not r.get("conectado"):
        structures.cerrar()
        r = structures.llamar(cmd, args)
    return r


def _ts(cmd: str, **args: Any) -> Any:
    try:
        return _structures(cmd, args)
    except (PuenteError, PuenteNoDisponible) as exc:
        raise ToolError(str(exc)) from None


def _tsd(cmd: str, timeout: int | None = None, **args: Any) -> Any:
    return _llamar(tsd, cmd, timeout=timeout, **args)


# --------------------------------------------------------------------------- #
# Estado general
# --------------------------------------------------------------------------- #
@server.tool()
def tekla_estado() -> dict[str, Any]:
    """Estado de los dos programas: si están abiertos, versión, modelo/documento activo y recuento de elementos."""
    r: dict[str, Any] = {"server_version": __version__}
    try:
        r["structures"] = _structures("estado")
    except (PuenteError, PuenteNoDisponible) as exc:
        r["structures"] = {"conectado": False, "aviso": str(exc)}
    try:
        e = tsd.llamar("estado")
        if e.get("hay_documento"):
            try:
                e["modelo"] = tsd.llamar("resumen")
            except PuenteError as exc:
                e["aviso"] = str(exc)
        if not e.get("abierto") and _proceso_abierto("TSD.exe"):
            e["aviso"] = _AVISO_TSD_DIALOGO
        r["structural_designer"] = e
    except (PuenteError, PuenteNoDisponible) as exc:
        r["structural_designer"] = {"abierto": False, "aviso": str(exc)}
    return r


_AVISO_TSD_DIALOGO = (
    "TSD está abierto pero no contesta por la API: suele ser un diálogo abierto (p. ej. «documento guardado "
    "automáticamente») o que aún está arrancando. Hay que cerrarlo en la pantalla de TSD."
)


def _captura(proceso: str, ancho_max: int) -> Image:
    r = _ts("captura", proceso=proceso, ancho_max=ancho_max)
    return Image(path=r["ruta"])


# --------------------------------------------------------------------------- #
# Tekla Structures
# --------------------------------------------------------------------------- #
@server.tool()
def ts_abrir_app() -> dict[str, Any]:
    """Arranca Tekla Structures. El usuario tiene que elegir licencia y modelo en su pantalla de inicio; después usa tekla_estado."""
    e = _ts("ping")
    exe = Path(e.get("tekla_bin") or "") / "TeklaStructures.exe"
    if not exe.is_file():
        raise ToolError("No encuentro TeklaStructures.exe.")
    subprocess.Popen([str(exe)], cwd=str(exe.parent))
    return {"arrancado": str(exe), "nota": "Elige entorno, licencia y modelo en la ventana de Tekla; luego llama a tekla_estado."}


@server.tool()
def ts_nuevo_modelo(nombre: str, carpeta: str = r"C:\TeklaStructuresModels", plantilla: str = "") -> dict[str, Any]:
    """Crea y abre un modelo nuevo de Tekla Structures (monousuario). Tekla tiene que estar ya abierto con un modelo."""
    return _ts("nuevo_modelo", nombre=nombre, carpeta=carpeta, plantilla=plantilla)


@server.tool()
def ts_abrir_modelo(carpeta: str) -> dict[str, Any]:
    """Abre un modelo de Tekla Structures por la ruta de su carpeta."""
    return _ts("abrir_modelo", carpeta=carpeta)


@server.tool()
def ts_guardar(comentario: str = "") -> dict[str, Any]:
    """Guarda el modelo de Tekla Structures."""
    return _ts("guardar", comentario=comentario)


@server.tool()
def ts_rejilla(
    xs: list[float],
    ys: list[float],
    zs: list[float],
    etiquetas_x: list[str] | None = None,
    etiquetas_y: list[str] | None = None,
    etiquetas_z: list[str] | None = None,
    reemplazar: bool = True,
) -> dict[str, Any]:
    """Crea la rejilla. xs, ys, zs son cotas ABSOLUTAS en mm (p. ej. xs=[0,5000,10000]). Por defecto sustituye a la que haya."""
    return _ts("rejilla", xs=xs, ys=ys, zs=zs, etiquetas_x=etiquetas_x, etiquetas_y=etiquetas_y, etiquetas_z=etiquetas_z, reemplazar=reemplazar)


@server.tool()
def ts_leer_rejilla() -> list[dict[str, Any]]:
    """Rejillas del modelo (X e Y como distancias relativas, Z absolutas, tal como las guarda Tekla)."""
    return _ts("leer_rejilla")


@server.tool()
def ts_crear_piezas(piezas: list[dict[str, Any]]) -> dict[str, Any]:
    """Crea pilares, vigas y riostras. Cada pieza: {tipo: "pilar"|"viga"|"riostra", inicio: [x,y,z], fin: [x,y,z],
    perfil: "HEB200", material: "S275JR", clase: "2", nombre, prefijo, uda: {..},
    posicion: {profundidad: MIDDLE|FRONT|BEHIND, plano: MIDDLE|LEFT|RIGHT, giro: FRONT|TOP|BACK|BELOW, angulo}}.
    Por defecto la viga cuelga de su línea (cara superior en la cota dada) y el pilar va centrado.
    Hormigón: perfil "400*400" y material "C25/30". Nombres de perfil: ts_perfiles.
    Zapata aislada: {tipo: "zapata", centro: [x,y,z cara superior], ancho (X), largo (Y), canto, material: "C25/30"}."""
    return _ts("crear_piezas", piezas=piezas)


@server.tool()
def ts_crear_losas(losas: list[dict[str, Any]]) -> dict[str, Any]:
    """Crea losas o chapas por contorno. Cada una: {contorno: [[x,y,z],...], espesor: 200, material: "C25/30", clase, nombre,
    tipo: "losa"|"chapa", huecos: [[[x,y,z],...], ...]}. La losa queda por debajo del contorno (cara superior en esa cota)."""
    return _ts("crear_losas", losas=losas)


@server.tool()
def ts_crear_huecos(huecos: list[dict[str, Any]]) -> dict[str, Any]:
    """Abre huecos pasantes en piezas existentes. Cada uno: {pieza: id o guid, contorno: [[x,y,z],...]}."""
    return _ts("crear_huecos", huecos=huecos)


@server.tool()
def ts_listar_piezas(
    tipo: str | None = None,
    nombre: str | None = None,
    perfil: str | None = None,
    material: str | None = None,
    clase: str | None = None,
    ids: list[int | str] | None = None,
    seleccion: bool = False,
    limite: int = 200,
    uda: list[str] | None = None,
) -> dict[str, Any]:
    """Piezas del modelo con id, guid, tipo (pilar, viga, riostra, losa, chapa), perfil, material, clase, extremos, peso y longitud.
    Filtros opcionales (nombre/perfil/material admiten * al final: "HEB*"). seleccion=True usa lo seleccionado en Tekla."""
    return _ts("listar_piezas", tipo=tipo, nombre=nombre, perfil=perfil, material=material, clase=clase, ids=ids, seleccion=seleccion or None, limite=limite, uda=uda)


@server.tool()
def ts_modificar_piezas(
    cambios: list[dict[str, Any]] | None = None,
    poner: dict[str, Any] | None = None,
    tipo: str | None = None,
    nombre: str | None = None,
    perfil: str | None = None,
    material: str | None = None,
    clase: str | None = None,
    ids: list[int | str] | None = None,
) -> dict[str, Any]:
    """Cambia piezas. O bien cambios=[{id, perfil?, material?, clase?, nombre?, inicio?, fin?, uda?}],
    o bien un filtro (tipo, nombre, perfil, material, clase, ids) y poner={perfil?, material?, clase?, nombre?}."""
    return _ts("modificar_piezas", cambios=cambios, poner=poner, tipo=tipo, nombre=nombre, perfil=perfil, material=material, clase=clase, ids=ids)


@server.tool()
def ts_borrar(
    ids: list[int | str] | None = None,
    tipo: str | None = None,
    nombre: str | None = None,
    perfil: str | None = None,
    clase: str | None = None,
    todo: bool = False,
) -> dict[str, Any]:
    """Borra objetos por ids o por filtro. Para vaciar el modelo entero (piezas y componentes): todo=True."""
    return _ts("borrar", ids=ids, tipo=tipo, nombre=nombre, perfil=perfil, clase=clase, todo=todo or None)


@server.tool()
def ts_pesos(agrupar: str = "perfil", tipo: str | None = None, clase: str | None = None, material: str | None = None) -> dict[str, Any]:
    """Peso total y desglose (kg, metros). agrupar: perfil | material | clase | nombre | tipo. Admite filtro."""
    return _ts("pesos", agrupar=agrupar, tipo=tipo, clase=clase, material=material)


@server.tool()
def ts_perfiles(buscar: str = "", limite: int = 100) -> dict[str, Any]:
    """Catálogo de perfiles de Tekla Structures. Sin «buscar» da las familias; con «buscar» (p. ej. "HEB" o "IPE3") los nombres."""
    return _ts("perfiles", buscar=buscar, limite=limite)


@server.tool()
def ts_materiales(buscar: str = "") -> list[str]:
    """Materiales del catálogo de Tekla Structures (p. ej. buscar="S275" o "C2")."""
    return _ts("materiales", buscar=buscar)


@server.tool()
def ts_crear_union(
    primaria: int | str,
    numero: int,
    secundarias: list[int | str] | None = None,
    atributos: str = "standard",
    parametros: dict[str, Any] | None = None,
    punto: list[float] | None = None,
) -> dict[str, Any]:
    """Inserta un componente de Tekla. Con secundarias es una unión (p. ej. 144 chapa de testa: primaria = pilar, secundaria = viga);
    sin secundarias es un detalle en la pieza primaria (p. ej. 1004 placa base, en el extremo inferior o en «punto»).
    numero = nº del componente en el catálogo de Tekla; atributos = fichero de propiedades guardado; parametros = atributos sueltos."""
    return _ts("crear_union", primaria=primaria, numero=numero, secundarias=secundarias, atributos=atributos, parametros=parametros, punto=punto)


@server.tool()
def ts_listar_componentes() -> list[dict[str, Any]]:
    """Uniones y detalles del modelo: id, número de componente, pieza primaria y secundarias."""
    return _ts("listar_componentes")


@server.tool()
def ts_exportar_ifc(ruta: str | None = None, version: str = "ifc4", vista: str | None = None) -> dict[str, Any]:
    """Exporta todo el modelo a IFC. version: ifc4 | ifc2x3 | ifc43. vista: REFERENCE_VIEW (defecto) | DESIGN_TRANSFER_VIEW.
    Sin ruta va a <modelo>\\IFC\\<modelo>.ifc."""
    return _ts("exportar_ifc", ruta=ruta, version=version, vista=vista)


@server.tool()
def ts_informe(plantilla: str, ruta: str | None = None) -> dict[str, Any]:
    """Genera un informe de Tekla con una plantilla (.rpt) del entorno, p. ej. "Assembly_List", y devuelve el texto.
    Nombres disponibles: ts_plantillas_informe."""
    return _ts("informe", plantilla=plantilla, ruta=ruta)


@server.tool()
def ts_plantillas_informe(buscar: str = "") -> dict[str, Any]:
    """Plantillas de informe (.rpt) para ts_informe: «activas» (las que ve el entorno y rol actuales) y «otros_entornos»
    (instaladas en otros entornos o roles; ts_informe también las usa)."""
    return _ts("plantillas_informe", buscar=buscar)


@server.tool()
def ts_captura(encuadrar: bool = True, ancho_max: int = 1500) -> Image:
    """Imagen de la ventana de Tekla Structures. encuadrar=True ajusta antes el zoom de las vistas a todo el modelo."""
    if encuadrar:
        try:
            structures.llamar("vista")
            time.sleep(1.0)
        except (PuenteError, PuenteNoDisponible):
            pass
    return _captura("TeklaStructures", ancho_max)


@server.tool()
def ts_ejecutar_csharp(code: str) -> Any:
    """Ejecuta C# contra la Open API de Tekla Structures (cuerpo de un método; variables: `model` (Tekla.Structures.Model.Model) y
    `args`; `Print(x)` escribe en la salida; `return` devuelve un valor). Ya están importados Tekla.Structures.Model, Geometry3d,
    Model.Operations, Catalogs, System.Linq y Newtonsoft.Json.Linq; alias TSM, T3D y TSMUI. Tras insertar o modificar: model.CommitChanges()."""
    return _ts("eval", code=code)


@server.tool()
def ts_edificio(
    xs: list[float],
    ys: list[float],
    zs: list[float],
    perfil_pilar: str = "HEB300",
    perfil_viga_x: str = "IPE400",
    perfil_viga_y: str = "IPE330",
    material: str = "S275JR",
    espesor_losa: float = 150,
    material_losa: str = "C25/30",
    huecos: list[list[list[float]]] | None = None,
    riostras: bool = True,
    perfil_riostra: str = "L100*10",
) -> dict[str, Any]:
    """Genera en Tekla Structures un edificio de pórticos de acero: rejilla, pilares en cada cruce (un tramo por planta), vigas en X
    y en Y en cada planta, una losa por planta (espesor_losa=0 para no ponerla) y cruces de arriostramiento en los vanos extremos de
    las cuatro fachadas. xs, ys = ejes en mm; zs = cotas, la primera es la base (p. ej. [0, 3500, 7000]).
    huecos = contornos en planta [[x,y],...] que se abren en todas las losas (escaleras, patinillos)."""
    if len(xs) < 2 or len(ys) < 2 or len(zs) < 2:
        raise ToolError("Hacen falta al menos 2 ejes en X, 2 en Y y 2 cotas en Z.")
    xs, ys, zs = sorted(xs), sorted(ys), sorted(zs)
    r: dict[str, Any] = {"rejilla": _ts("rejilla", xs=xs, ys=ys, zs=zs)}
    pz: list[dict[str, Any]] = []
    for z0, z1 in zip(zs, zs[1:]):
        for x in xs:
            for y in ys:
                pz.append({"tipo": "pilar", "inicio": [x, y, z0], "fin": [x, y, z1], "perfil": perfil_pilar, "material": material})
    for z in zs[1:]:
        for y in ys:
            for x0, x1 in zip(xs, xs[1:]):
                pz.append({"tipo": "viga", "inicio": [x0, y, z], "fin": [x1, y, z], "perfil": perfil_viga_x, "material": material})
        for x in xs:
            for y0, y1 in zip(ys, ys[1:]):
                pz.append({"tipo": "viga", "inicio": [x, y0, z], "fin": [x, y1, z], "perfil": perfil_viga_y, "material": material})
    if riostras:
        for z0, z1 in zip(zs, zs[1:]):
            for y in (ys[0], ys[-1]):
                for x0, x1 in ((xs[0], xs[1]), (xs[-2], xs[-1])) if len(xs) > 2 else ((xs[0], xs[1]),):
                    pz.append({"tipo": "riostra", "inicio": [x0, y, z0], "fin": [x1, y, z1], "perfil": perfil_riostra, "material": material})
                    pz.append({"tipo": "riostra", "inicio": [x1, y, z0], "fin": [x0, y, z1], "perfil": perfil_riostra, "material": material})
            for x in (xs[0], xs[-1]):
                for y0, y1 in ((ys[0], ys[1]), (ys[-2], ys[-1])) if len(ys) > 2 else ((ys[0], ys[1]),):
                    pz.append({"tipo": "riostra", "inicio": [x, y0, z0], "fin": [x, y1, z1], "perfil": perfil_riostra, "material": material})
                    pz.append({"tipo": "riostra", "inicio": [x, y1, z0], "fin": [x, y0, z1], "perfil": perfil_riostra, "material": material})
    c = _ts("crear_piezas", piezas=pz)
    r["piezas"] = {"creadas": c["creadas"], "errores": c["errores"][:10]}
    if espesor_losa > 0:
        losas = []
        for z in zs[1:]:
            losas.append({
                "contorno": [[xs[0], ys[0], z], [xs[-1], ys[0], z], [xs[-1], ys[-1], z], [xs[0], ys[-1], z]],
                "espesor": espesor_losa, "material": material_losa,
                "huecos": [[[p[0], p[1], z] for p in h] for h in (huecos or [])],
            })
        lo = _ts("crear_losas", losas=losas)
        r["losas"] = {"creadas": lo["creadas"], "errores": lo["errores"][:10]}
    r["pesos"] = _ts("pesos", agrupar="tipo")
    try:
        structures.llamar("vista")
    except (PuenteError, PuenteNoDisponible):
        pass
    return r


# --------------------------------------------------------------------------- #
# Tekla Structural Designer
# --------------------------------------------------------------------------- #
@server.tool()
def tsd_abrir_app(wait_seconds: int = 180) -> dict[str, Any]:
    """Arranca Tekla Structural Designer si no está abierto y espera a que conteste por la API."""
    e = _tsd("estado")
    if e.get("abierto"):
        return {"ya_abierto": True, **e}
    if _proceso_abierto("TSD.exe"):
        # Puede ser un puente con la conexión rota (arrancó antes que TSD) o un diálogo: primero reiniciar el puente.
        tsd.cerrar()
        e = _tsd("estado")
        if e.get("abierto"):
            return {"ya_abierto": True, "puente_reiniciado": True, **e}
        raise ToolError(_AVISO_TSD_DIALOGO)
    try:
        return _tsd("arrancar", timeout=wait_seconds + 30)
    except ToolError as exc:
        if not _proceso_abierto("TSD.exe"):
            raise
        # Si el puente intentó conectar mientras TSD cargaba, se queda con el canal roto (error vacío): reiniciarlo
        # y esperar a que TSD conteste (14-nov: pasó al abrir TSD tras cambiar la norma).
        fin = time.time() + wait_seconds
        while time.time() < fin:
            tsd.cerrar()
            try:
                e = _tsd("estado")
                if e.get("abierto"):
                    return {"arrancado": True, "puente_reiniciado": True, **e}
            except ToolError:
                pass
            time.sleep(5)
        raise ToolError(f"TSD ha arrancado pero no contesta. {_AVISO_TSD_DIALOGO} ({exc})") from None


_NORMAS_TSD = {  # nombre corto -> (DefaultHeadCode, SectionDefaultsCountry) del archivo de ajustes de TSD
    "aci": ("UnitedStatesAISC", "USA"),
    "eurocodigo": ("EuropeEC", "Europe"),
    "uk": ("UnitedKingdomEC", "UK"),
}


def _normas_tsd() -> dict[str, tuple[str, str]]:
    """Normas conocidas más las que añada el usuario en el JSON de la variable TEKLA_MCP_NORMAS:
    {"nombre": ["DefaultHeadCode", "SectionDefaultsCountry"]}, con los valores del archivo de ajustes de TSD."""
    normas = dict(_NORMAS_TSD)
    ruta = os.environ.get("TEKLA_MCP_NORMAS")
    if not ruta:
        return normas
    try:
        extra = json.loads(Path(ruta).read_text(encoding="utf-8-sig"))
        for nombre, (head, pais) in extra.items():
            if not all(isinstance(v, str) and v.isalnum() for v in (head, pais)):
                raise ValueError(f"«{nombre}» necesita dos textos: norma y país")
            normas[_clave_norma(nombre)] = (head, pais)
    except (OSError, ValueError, TypeError, AttributeError) as exc:
        raise ToolError(f"No puedo leer las normas de TEKLA_MCP_NORMAS ({ruta}): {exc}") from None
    return normas


def _clave_norma(norma: str) -> str:
    return norma.strip().lower().replace("ó", "o")


def _norma_pedida(norma: str | None) -> tuple[str, str]:
    """(nombre corto, código de TSD). La norma la decide el proyecto: sin ella no se crea ningún documento."""
    normas = _normas_tsd()
    if not norma or not norma.strip():
        raise ToolError(f"Falta la norma de cálculo. Pregunta al usuario con cuál trabaja el proyecto: {', '.join(normas)}.")
    clave = _clave_norma(norma)
    if clave not in normas:
        raise ToolError(f"Norma «{norma}» no reconocida: usa {', '.join(normas)}. Se pueden añadir más con TEKLA_MCP_NORMAS.")
    return clave, normas[clave][0]


def _misma_norma(a: str | None, b: str | None) -> bool:
    return bool(a and b) and a.casefold() == b.casefold()  # la API dice UnitedStatesAisc y el archivo UnitedStatesAISC


def _documento_nuevo_tsd(norma: str | None) -> dict[str, Any]:
    """Crea el documento solo si va a nacer con la norma pedida: la API no puede cambiarla después."""
    clave, head = _norma_pedida(norma)
    como = (f"Cierra TSD (guardando lo que quieras conservar), llama a tsd_norma_por_defecto(\"{clave}\"), "
            "ábrelo con tsd_abrir_app y repite.")
    actuales = [m.group(1) for p in _ajustes_tsd() if (m := _HEAD_CODE.search(p.read_bytes().decode("utf-8")))]
    if actuales and not any(_misma_norma(a, head) for a in actuales):
        raise ToolError(f"TSD crea ahora los documentos con {', '.join(actuales)} y has pedido {head}. No he creado nada. {como}")
    r = _tsd("nuevo")
    if not _misma_norma(r.get("norma"), head):
        raise ToolError(f"El documento nuevo ha salido con {r.get('norma')} y no con {head}: no lo uses. {como}")
    return r


_HEAD_CODE = re.compile(r"<DefaultHeadCode>(\w+)</DefaultHeadCode>")


def _ajustes_tsd() -> list[Path]:
    """Archivo de la configuración activa (Settings\\Manager.xml -> ActiveSettingsName) de cada versión instalada."""
    raiz = Path(os.environ.get("LOCALAPPDATA", "")) / "Trimble" / "Tekla Structural Designer"
    r = []
    for man in raiz.glob("*/Settings/Manager.xml"):
        m = re.search(r"<ActiveSettingsName>(.+?)</ActiveSettingsName>", man.read_bytes().decode("utf-8"))
        if m and (p := man.parent / f"{m.group(1)}.xml").is_file():
            r.append(p)
    return r


@server.tool()
def tsd_norma_por_defecto(norma: str | None = None) -> dict[str, Any]:
    """Norma con la que TSD crea los documentos NUEVOS (la API no puede cambiar la de un documento).
    Sin norma: dice la actual. norma: "aci" (ACI 318 / AISC, United States), "eurocodigo", "uk"
    o las que añada el JSON de la variable TEKLA_MCP_NORMAS. Pregunta siempre al usuario la norma del proyecto.
    Para cambiarla, TSD tiene que estar CERRADO (lee el archivo al arrancar y lo reescribe al salir). Las unidades no
    cambian. Después: tsd_abrir_app y tsd_nuevo (o tekla_a_tsd) y comprobar la norma con tekla_estado."""
    archivos = _ajustes_tsd()
    if not archivos:
        raise ToolError("No encuentro el archivo de ajustes de TSD (LOCALAPPDATA\\Trimble\\Tekla Structural Designer\\<versión>\\Settings).")
    leer = lambda p: _HEAD_CODE.search(p.read_bytes().decode("utf-8"))
    actual = {str(p): (m.group(1) if (m := leer(p)) else None) for p in archivos}
    if norma is None:
        return {"ajustes": actual, "opciones": {k: v[0] for k, v in _normas_tsd().items()}}
    clave, _ = _norma_pedida(norma)
    if _proceso_abierto("TSD.exe"):
        raise ToolError("TSD está abierto: ciérralo (guardando lo que quieras conservar) y vuelve a llamar. "
                        "Si se cambia con TSD abierto, TSD lo pisa al salir.")
    head, pais = _normas_tsd()[clave]
    cambiados, barras = [], []
    for p in archivos:
        txt = p.read_bytes().decode("utf-8")  # en bytes: conserva saltos de línea y BOM tal cual
        nuevo = re.sub(r"<DefaultHeadCode>\w+</DefaultHeadCode>", f"<DefaultHeadCode>{head}</DefaultHeadCode>", txt, count=1)
        nuevo = re.sub(r"<SectionDefaultsCountry>\w+</SectionDefaultsCountry>", f"<SectionDefaultsCountry>{pais}</SectionDefaultsCountry>", nuevo, count=1)
        if clave == "aci":
            # Los diámetros de armado de la configuración son europeos (Ø12 fijo): con ACI TSD armaría todo con #3.
            nuevo, barras = ajustes_tsd.barras_aci(nuevo)
            # Recubrimientos de la configuración regional (30 mm en vigas, 40 en zapatas): ACI pide 40 y 75.
            nuevo, recub = ajustes_tsd.recubrimientos_aci(nuevo)
            # Zapatas con barras sueltas, no con malla electrosoldada.
            nuevo, mallas = ajustes_tsd.sin_mallas_cimentacion(nuevo)
            barras += recub + mallas
        elif clave == "eurocodigo":
            # La configuración de España fija Ø12 como mínimo y máximo: rangos europeos razonables (B 500).
            nuevo, barras = ajustes_tsd.barras_eurocodigo(nuevo)
        if nuevo != txt:
            copia = p.with_suffix(".xml.bak")
            if not copia.exists():
                copia.write_bytes(txt.encode("utf-8"))
            p.write_bytes(nuevo.encode("utf-8"))
            cambiados.append(str(p))
    r = {"norma": head, "cambiados": cambiados, "antes": actual,
         "siguiente": "tsd_abrir_app, luego tsd_nuevo (o tekla_a_tsd) y comprobar con tekla_estado que la norma es " + head}
    if barras:
        r["barras_aci" if clave == "aci" else "barras"] = barras
    if clave != "aci":
        r["nota"] = ("Los diámetros de armado no se tocan al volver de ACI: para recuperar los europeos, restaura la copia "
                     ".xml.bak con TSD cerrado.")
    return r


@server.tool()
def tsd_nuevo(norma: str) -> dict[str, Any]:
    """Documento nuevo en TSD con la norma del proyecto: "aci", "eurocodigo", "uk" o una añadida. No la supongas: si el
    usuario no la ha dicho, pregúntasela. Si TSD está configurado con otra, no crea nada y explica cómo cambiarla.
    El documento anterior queda abierto en otra pestaña."""
    return _documento_nuevo_tsd(norma)


@server.tool()
def tsd_abrir(ruta: str) -> dict[str, Any]:
    """Abre un documento .tsmd de TSD."""
    return _tsd("abrir", ruta=ruta)


@server.tool()
def tsd_guardar(ruta: str | None = None, solo_copia: bool = False) -> dict[str, Any]:
    """Guarda el documento de TSD. Con una ruta nueva es «Guardar como»: guarda, cierra el documento y abre el nuevo
    archivo, que pasa a ser el de trabajo (solo_copia=True guarda una copia y sigue con el actual). La primera vez
    hace falta «ruta» (.tsmd)."""
    return _tsd("guardar", ruta=ruta, solo_copia=solo_copia or None)


@server.tool()
def tsd_niveles(crear: list[float] | None = None) -> list[dict[str, Any]]:
    """Niveles de construcción del documento. crear=[3500, 7000] añade los que falten (cotas en mm)."""
    return _tsd("niveles", crear=crear)


@server.tool()
def tsd_secciones(buscar: str = "", limite: int = 80) -> dict[str, Any]:
    """Catálogo de secciones de acero de TSD para la norma del documento. Nombres tipo "HE 300 A", "IPE 400", "Euro SHS 100x100x5.0"."""
    return _tsd("secciones", buscar=buscar, limite=limite, timeout=300)


@server.tool()
def tsd_materiales() -> dict[str, Any]:
    """Grados de acero y hormigón disponibles en TSD para la norma del documento."""
    return _tsd("materiales")


@server.tool()
def tsd_crear_miembros(miembros: list[dict[str, Any]]) -> dict[str, Any]:
    """Crea pilares, vigas y riostras en TSD. Cada miembro: {tipo: "pilar"|"viga"|"riostra", inicio: [x,y,z], fin: [x,y,z],
    seccion: "HE 200 B" (opcional), material: "S275 JR" (opcional), autodiseno: bool, extremos: "empotrado"|"articulado",
    hormigon: {canto, ancho}}. Sin sección, TSD la elige al dimensionar (autodiseño). Con sección y autodiseno=False solo la comprueba.
    Los pilares generan su apoyo en la base. Crea los niveles y puntos que hagan falta. Devuelve el índice de cada miembro."""
    return _tsd("crear_miembros", miembros=miembros, timeout=600)


@server.tool()
def tsd_listar_miembros(tipo: str | None = None, indices: list[int] | None = None, limite: int = 300) -> dict[str, Any]:
    """Miembros de TSD: índice, nombre, tipo, extremos, sección, grado y, si está calculado, estado y aprovechamiento."""
    return _tsd("listar_miembros", tipo=tipo, indices=indices, limite=limite, timeout=600)


@server.tool()
def tsd_modificar_miembros(cambios: list[dict[str, Any]]) -> dict[str, Any]:
    """Cambia sección o autodiseño: cambios=[{indice, seccion?: "IPE 300", autodiseno?: bool}]."""
    return _tsd("modificar_miembros", cambios=cambios, timeout=600)


@server.tool()
def tsd_crear_losas(losas: list[dict[str, Any]]) -> dict[str, Any]:
    """Crea losas en TSD: [{contorno: [[x,y,z],...], espesor: 150}]. Reparten su carga a las vigas del contorno y hacen de diafragma."""
    return _tsd("crear_losas", losas=losas)


@server.tool()
def tsd_apoyos(fijacion: str | None = None, puntos: list[list[float]] | None = None) -> dict[str, Any]:
    """Lista los apoyos. Con fijacion="empotrado" o "articulado" cambia todos (o solo los de «puntos»)."""
    return _tsd("apoyos", fijacion=fijacion, puntos=puntos)


@server.tool()
def tsd_borrar(miembros: list[int] | None = None, losas: list[int] | None = None, todo: bool = False) -> dict[str, Any]:
    """Borra miembros o losas por índice; todo=True borra miembros, losas y muros."""
    return _tsd("borrar", miembros=miembros, losas=losas, todo=todo or None)


@server.tool()
def tsd_casos(crear: list[dict[str, Any]] | None = None) -> dict[str, Any]:
    """Casos de carga y combinaciones. crear=[{nombre, tipo}] añade casos; tipo: Dead, Imposed, RoofImposed, Wind, Snow...
    Un documento nuevo ya trae peso propio, "Dead", "Servicios" e "Imposed"."""
    return _tsd("casos", crear=crear)


@server.tool()
def tsd_cargas(cargas: list[dict[str, Any]]) -> dict[str, Any]:
    """Añade cargas. Cada una lleva «caso» (nombre, tipo o nº) y:
    - {tipo: "lineal", miembro: índice, valor: kN/m, direccion: "Z"|"X"|"Y"} (uniforme en todo el vano; Z positivo = hacia abajo)
    - {tipo: "losa", losa: índice de losa, valor: kN/m²} (positivo = hacia abajo)
    - {tipo: "nodo", punto: [x,y,z], fx, fy, fz en kN} (ejes globales)."""
    return _tsd("cargas", cargas=cargas)


@server.tool()
def tsd_crear_combinacion(nombre: str, factores: list[dict[str, Any]], peso_propio: bool = True,
                          peso_propio_factor: float | None = None) -> dict[str, Any]:
    """Crea una combinación. factores=[{caso: "Dead", resistencia: 1.35, servicio: 1.0}, {caso: "Imposed", resistencia: 1.5}].
    Factor negativo = signo contrario (sismo -Sx). El peso propio (y el de losas) entra solo (peso_propio=True) con el
    factor del primer caso Dead de la lista, o con peso_propio_factor si se da. Con ACI/AISC la combinación queda LRFD."""
    extra = {} if peso_propio_factor is None else {"peso_propio_factor": peso_propio_factor}
    return _tsd("crear_combinacion", nombre=nombre, factores=factores, peso_propio=peso_propio, **extra)


@server.tool()
def tsd_validar() -> dict[str, Any]:
    """Valida el modelo de TSD y devuelve los avisos."""
    return _tsd("validar")


@server.tool()
def tsd_calcular(diseno: str = "acero", tipo: str = "gravity") -> dict[str, Any]:
    """Análisis estático + dimensionado. diseno: acero | hormigon | todo | no. tipo: gravity | full.
    Devuelve el estado, los avisos del análisis (mecanismos, inestabilidad) y el resumen de aprovechamientos."""
    r = _tsd("calcular", diseno=diseno, tipo=tipo, timeout=1800)
    if r.get("diseno") not in (None, "Actual"):
        r["aviso"] = "El dimensionado no ha terminado bien: los aprovechamientos del resumen pueden ser de un cálculo anterior. Mira avisos_analisis."
    return r


@server.tool()
def tsd_resultados(solo_fallos: bool = False) -> dict[str, Any]:
    """Resultado por miembro tras tsd_calcular: sección final, grado, estado (Pass/Warning/Fail) y aprovechamiento."""
    return _tsd("resultados", solo_fallos=solo_fallos or None, timeout=600)


@server.tool()
def tsd_armado(
    indices: list[int] | None = None,
    nombres: list[str] | None = None,
    comprobaciones: bool = True,
    max_comprobaciones: int = 6,
    grillage: bool = False,
) -> dict[str, Any]:
    """Armado de hormigón que ha calculado TSD (tras tsd_calcular con diseno="hormigon") y qué lo gobierna.
    Por miembro: barras longitudinales (n, diámetro mm, área mm², cara superior/inferior y posición apoyo/vano en vigas),
    estribos (diámetro, separación mm, ramas) y «gobierna»: la comprobación con mayor aprovechamiento y dónde se da
    (región, combinación), sacada de la memoria de cálculo. Sin indices ni nombres: todos los miembros de hormigón.
    comprobaciones=False es mucho más rápido (no lee la memoria). grillage=True incluye también el análisis
    «Grillage Chase Down» que TSD usa para las cargas de gravedad."""
    return _tsd("armado", indices=indices, nombres=nombres, comprobaciones=comprobaciones,
                max_comprobaciones=max_comprobaciones, grillage=grillage, timeout=1800)


@server.tool()
def tsd_zapatas(
    crear: bool = False,
    pilares: list[int] | None = None,
    ancho: float | None = None,
    largo: float | None = None,
    canto: float | None = None,
    autodiseno: bool = True,
    material: str | None = None,
    q_adm: float | None = None,
    relleno: float | None = None,
    deslizamiento_impedido: bool | None = None,
) -> dict[str, Any]:
    """Zapatas aisladas en TSD. Sin crear: lista las que hay con tamaño (mm), hormigón, tensión admisible, estado,
    aprovechamiento y armado inferior/superior (diámetro, separación, dirección, As mm²/m).
    crear=True: crea una bajo cada pilar de base (el que nace en un apoyo) que no tenga, o solo bajo `pilares` (índices
    de TSD). ancho = dirección 1, largo = dirección 2, canto en mm; autodiseno deja que TSD ajuste tamaño y canto;
    q_adm = tensión admisible del terreno en kPa; material = hormigón de tsd_materiales.
    relleno = tierra sobre la zapata en mm (Df − canto): sin él TSD no cuenta su peso y las zapatas de esquina con poco
    axil «vuelcan». deslizamiento_impedido = True si hay vigas de riostra que lo impiden.
    OJO: la API no dimensiona zapatas (tsd_calcular no las incluye). Tras crear, el usuario pulsa en TSD la pestaña
    CIMENTACIONES -> grupo «Diseño aislado» -> «Diseñar bases de zapata» (en inglés, Foundations -> Design Pad Bases; el
    de losas de cimentación es para plateas) y se vuelve a llamar a tsd_zapatas para leer el resultado."""
    args: dict[str, Any] = {}
    if crear:
        args["crear"] = {k: v for k, v in {"pilares": pilares, "ancho": ancho, "largo": largo, "canto": canto,
                                             "autodiseno": autodiseno, "material": material, "q_adm": q_adm,
                                             "relleno": relleno, "deslizamiento_impedido": deslizamiento_impedido}.items() if v is not None}
    return _tsd("zapatas", timeout=600, **args)


@server.tool()
def tsd_reacciones(caso: str | int | None = None, combinacion: int | None = None) -> dict[str, Any]:
    """Reacciones en los apoyos (kN, kNm) para un caso de carga o una combinación (por índice; por defecto la primera)."""
    return _tsd("reacciones", caso=caso, combinacion=combinacion, timeout=600)


@server.tool()
def tsd_captura(ancho_max: int = 1500) -> Image:
    """Imagen de la ventana de Tekla Structural Designer."""
    return _captura("TSD", ancho_max)


@server.tool()
def tsd_ejecutar_csharp(code: str) -> Any:
    """Ejecuta un script C# (async) contra la API de TSD. Variables: App, Doc, Model (TSD.API.Remoting.Structure.IModel), ct, args;
    Print(x) escribe en la salida; `return` devuelve un valor. Unidades internas: mm y N. Referencia de la API: docs/tsd_api_26.2.txt."""
    return _tsd("eval", code=code, timeout=1800)


# --------------------------------------------------------------------------- #
# Entre los dos programas
# --------------------------------------------------------------------------- #
def _ruta_enlace() -> Path:
    e = _ts("estado")
    if not e.get("conectado"):
        raise ToolError(e.get("aviso") or "Tekla Structures no está conectado.")
    return Path(e["carpeta"]) / "tekla_mcp_enlace.json"


def _catalogo_tsd() -> dict[str, str]:
    return perfiles.indice(_tsd("secciones", todas=True, timeout=600))


def _catalogo_ts() -> dict[str, str]:
    return perfiles.indice(_ts("perfiles", todos=True)["perfiles"])


@server.tool()
def tekla_a_tsd(
    norma: str,
    autodiseno: bool = True,
    nuevo_documento: bool = True,
    incluir_losas: bool = True,
    base: str | None = "empotrado",
    clase: str | None = None,
    nombre: str | None = None,
) -> dict[str, Any]:
    """Pasa el modelo de Tekla Structures a Tekla Structural Designer: pilares, vigas, riostras y losas, con el perfil y el
    material equivalentes en el catálogo de TSD. norma: la del proyecto ("aci", "eurocodigo", "uk" o una añadida); no la
    supongas, pregúntasela al usuario. autodiseno=True deja que TSD redimensione; False comprueba los perfiles actuales.
    base: "empotrado" | "articulado" para los apoyos de los pilares. Filtros opcionales por clase o nombre de Tekla.
    Guarda la correspondencia pieza<->miembro en <modelo>\\tekla_mcp_enlace.json para tekla_tsd_a_structures.
    Después: tsd_cargas, tsd_crear_combinacion y tsd_calcular."""
    _, head = _norma_pedida(norma)
    piezas = _ts("listar_piezas", limite=100000, con_peso=True, clase=clase, nombre=nombre)["piezas"]
    estado = _tsd("estado")
    if not estado.get("abierto"):
        raise ToolError("Tekla Structural Designer no está abierto: usa tsd_abrir_app.")
    if nuevo_documento or not estado.get("hay_documento"):
        _documento_nuevo_tsd(norma)
    mats = _tsd("materiales")
    if not _misma_norma(mats.get("norma"), head):
        raise ToolError(f"El documento abierto en TSD usa {mats.get('norma')} y has pedido {head}: no he pasado nada.")
    cat = _catalogo_tsd()
    miembros: list[dict[str, Any]] = []
    origen: list[dict[str, Any]] = []
    losas: list[dict[str, Any]] = []
    omitidas: list[dict[str, Any]] = []
    sin_equivalente: dict[str, int] = {}
    equivalentes: dict[str, str] = {}
    for p in piezas:
        t = p["tipo"]
        if t in ("pilar", "viga", "riostra"):
            if (p.get("longitud_mm") or 1e9) < 300 or perfiles.canon(p["perfil"]).startswith("PL"):
                omitidas.append({"id": p["id"], "motivo": "pieza auxiliar (chapa o tramo corto)"})
                continue
            m: dict[str, Any] = {"tipo": t, "inicio": p["inicio"], "fin": p["fin"]}
            if perfiles.es_hormigon(p["material"]):
                rect = perfiles.seccion_rectangular(p["perfil"])
                if rect is None:
                    omitidas.append({"id": p["id"], "motivo": f"sección de hormigón no rectangular: {p['perfil']}"})
                    continue
                m["hormigon"] = {"canto": rect[0], "ancho": rect[1]}
                mat = perfiles.buscar_material(p["material"], mats["hormigon"])
            else:
                sec = cat.get(perfiles.canon(p["perfil"]))
                if sec is None:
                    sin_equivalente[p["perfil"]] = sin_equivalente.get(p["perfil"], 0) + 1
                    m["autodiseno"] = True
                else:
                    m["seccion"] = sec
                    m["autodiseno"] = autodiseno
                mat = perfiles.buscar_material(p["material"], mats["acero"])
            if mat:
                m["material"] = mat
                if not perfiles.canon_material(p["material"]).startswith(perfiles.canon_material(mat)):
                    equivalentes[p["material"]] = mat
            miembros.append(m)
            origen.append(p)
        elif t == "losa" and incluir_losas:
            esp = perfiles.espesor_placa(p["perfil"])
            cont = p.get("contorno") or []
            if esp is None or len(cont) < 3:
                omitidas.append({"id": p["id"], "motivo": "losa sin espesor o contorno legible"})
                continue
            losas.append({"contorno": cont, "espesor": esp})
        else:
            omitidas.append({"id": p["id"], "motivo": f"tipo {t} no se calcula"})
    if not miembros:
        raise ToolError("No hay pilares, vigas ni riostras que pasar en el modelo de Tekla Structures.")
    # vigas modeladas hasta la cara exterior del apoyo: en TSD serían voladizos de extremo libre sin esfuerzos en los
    # extremos del vano; se recortan hasta el apoyo (geometria.recortes)
    rec = geometria.recortes(origen)
    for m, p in zip(miembros, origen):
        if p["id"] in rec:
            m["inicio"], m["fin"] = rec[p["id"]]["inicio"], rec[p["id"]]["fin"]
    cm = _tsd("crear_miembros", miembros=miembros, timeout=1800)
    enlace = []
    for c in cm["miembros"]:
        p = origen[c["i"]]
        enlace.append({
            "ts_id": p["id"], "ts_guid": p["guid"], "perfil_ts": p["perfil"], "tipo": p["tipo"],
            "tsd_indice": c["indice"], "tsd_id": c["id"], "tsd_nombre": c["nombre"], "seccion_tsd": miembros[c["i"]].get("seccion"),
        })
    r: dict[str, Any] = {"miembros_creados": cm["creados"], "errores": cm["errores"][:15]}
    if rec:
        r["vigas_recortadas"] = [{"ts_id": k, "recorte_inicio_mm": v["recorte_inicio"], "recorte_fin_mm": v["recorte_fin"]}
                                 for k, v in rec.items()]
        r["nota_recorte"] = ("Esas vigas sobresalían de su último apoyo (hasta la cara exterior): en TSD van recortadas "
                             "hasta el apoyo para que el vano tenga esfuerzos en sus extremos.")
    if losas:
        lo = _tsd("crear_losas", losas=losas, timeout=1800)
        r["losas_creadas"] = lo["creadas"]
        r["losas_indices"] = [x.get("losa") for x in lo["losas"]]
        if lo["errores"]:
            r["errores_losas"] = lo["errores"][:10]
    if base:
        r["apoyos"] = _tsd("apoyos", fijacion=base)["modificados"]
    ruta = _ruta_enlace()
    ruta.write_text(json.dumps({"creado": time.strftime("%Y-%m-%d %H:%M:%S"), "enlace": enlace}, ensure_ascii=False, indent=1), encoding="utf-8")
    r["enlace"] = str(ruta)
    r["omitidas"] = len(omitidas)
    if omitidas:
        r["omitidas_detalle"] = omitidas[:10]
    if sin_equivalente:
        r["perfiles_sin_equivalente_en_tsd"] = sin_equivalente
        r["nota"] = "Esos perfiles no existen en el catálogo de TSD: sus miembros van en autodiseño."
    if equivalentes:
        r["materiales_equivalentes"] = equivalentes
        r["nota_materiales"] = (f"La norma de TSD ({mats.get('norma', '?')}) nombra los materiales de otra forma: se ha puesto el de "
                                "resistencia igual o inmediatamente inferior. Cámbialo en TSD si quieres el valor exacto.")
    r["tsd"] = _tsd("resumen")
    return r


def _comparar(aplicar: bool) -> dict[str, Any]:
    ruta = _ruta_enlace()
    if not ruta.is_file():
        raise ToolError(f"No hay enlace ({ruta}): primero pasa el modelo con tekla_a_tsd.")
    datos = json.loads(ruta.read_text(encoding="utf-8"))
    enlace = datos["enlace"]
    lista_mi = _tsd("listar_miembros", limite=100000, timeout=1800)["miembros"]
    mi = {m["indice"]: m for m in lista_mi}
    actuales = {p["id"]: p for p in _ts("listar_piezas", limite=100000, ids=[e["ts_id"] for e in enlace])["piezas"]} if enlace else {}
    # las vigas que tekla_a_tsd recortó hasta su apoyo se buscan en TSD con los extremos recortados
    rec = geometria.recortes(list(actuales.values()))
    cat = _catalogo_ts()
    cambios, iguales, problemas = [], 0, []
    sin_equivalente: dict[str, int] = {}
    sin_cambiar: list[dict[str, Any]] = []
    aproximados: dict[str, int] = {}
    reenlazadas = 0
    for e in enlace:
        p = actuales.get(e["ts_id"])
        if p is None:
            problemas.append({"ts_id": e["ts_id"], "motivo": "ya no existe en Tekla Structures"})
            continue
        m = mi.get(e["tsd_indice"])
        ini, fin = (rec[p["id"]]["inicio"], rec[p["id"]]["fin"]) if p["id"] in rec else (p["inicio"], p["fin"])
        s = geometria.contiene(m, ini, fin) if m else None
        if s is None:
            # TSD fusiona vigas colineales al calcular: se busca por geometría el miembro (y el vano) que contiene la pieza.
            hallado = geometria.buscar(lista_mi, ini, fin)
            if hallado is None:
                problemas.append({"ts_id": e["ts_id"], "motivo": "ya no existe en TSD"})
                continue
            m, vano = hallado
            e["tsd_indice"], e["tsd_id"], e["tsd_nombre"] = m["indice"], m.get("id"), m.get("nombre")
            reenlazadas += 1
        else:
            vano = geometria.vano_en(m, s)
        sec = (vano or {}).get("seccion") or m.get("seccion")
        if not sec:
            continue
        estado = (vano or {}).get("estado_static") or m.get("estado")
        ratio = (vano or {}).get("ratio_static") if vano else m.get("ratio")
        if perfiles.es_hormigon(p.get("material") or ""):
            rect_tsd, rect_ts = perfiles.seccion_rectangular_tsd(sec), perfiles.seccion_rectangular(p["perfil"])
            if rect_tsd is None or rect_tsd == rect_ts:
                iguales += 1
                continue
            cambios.append({"id": e["ts_id"], "tipo": e["tipo"], "perfil_antes": p["perfil"], "perfil": f"{rect_tsd[0]:g}*{rect_tsd[1]:g}",
                            "seccion_tsd": sec, "estado": estado, "ratio": ratio})
            continue
        clave = perfiles.canon(sec)
        perfil = cat.get(clave)
        aproximado = False
        if perfil is None:
            perfil = next((cat[k] for k in perfiles.superiores(clave) if k in cat), None)
            if perfil is None:
                k2 = perfiles.tubo_mas_grueso(clave, cat)
                perfil = cat[k2] if k2 else None
            aproximado = perfil is not None
        if perfil is None:
            sin_equivalente[sec] = sin_equivalente.get(sec, 0) + 1
            sin_cambiar.append({"id": e["ts_id"], "perfil_actual": p["perfil"], "seccion_tsd": sec})
            continue
        if aproximado:
            aproximados[f"{sec} -> {perfil}"] = aproximados.get(f"{sec} -> {perfil}", 0) + 1
        if perfiles.canon(perfil) == perfiles.canon(p["perfil"]):
            iguales += 1
            continue
        cambios.append({"id": e["ts_id"], "tipo": e["tipo"], "perfil_antes": p["perfil"], "perfil": perfil, "seccion_tsd": sec,
                        "estado": estado, "ratio": ratio})
    if reenlazadas:
        ruta.write_text(json.dumps(datos, ensure_ascii=False, indent=1), encoding="utf-8")
    r: dict[str, Any] = {"enlazadas": len(enlace), "iguales": iguales, "con_cambio": len(cambios), "problemas": problemas[:20]}
    if reenlazadas:
        r["reenlazadas"] = reenlazadas
        r["nota_enlace"] = "TSD fusionó vigas colineales al calcular: esas piezas se han vuelto a enlazar por geometría."
    resumen: dict[str, int] = {}
    for c in cambios:
        k = f"{c['tipo']}: {c['perfil_antes']} -> {c['perfil']}"
        resumen[k] = resumen.get(k, 0) + 1
    r["resumen_cambios"] = resumen
    if aproximados:
        r["aproximados_al_superior"] = aproximados
        r["nota"] = "Tekla Structures no tiene esos perfiles en su catálogo: se pone uno más pesado que lo cubre (lado seguro). El canto puede cambiar."
    if sin_equivalente:
        r["sin_equivalente_en_structures"] = sin_equivalente
        r["piezas_sin_cambiar"] = sin_cambiar[:60]
        r["aviso"] = (f"{len(sin_cambiar)} piezas siguen con su perfil anterior, que puede ser MENOR que el calculado: Tekla Structures "
                      "no tiene la sección de TSD ni una sustituta segura. Díselo al usuario y elige el perfil a mano.")
    if aplicar and cambios:
        antes = _ts("pesos", agrupar="tipo")["peso_total_kg"]
        mod = _ts("modificar_piezas", cambios=[{"id": c["id"], "perfil": c["perfil"]} for c in cambios])
        r["modificadas"] = mod["modificadas"]
        r["errores"] = mod["errores"][:15]
        despues = _ts("pesos", agrupar="tipo")["peso_total_kg"]
        r["peso_antes_kg"], r["peso_despues_kg"] = antes, despues
    else:
        r["cambios"] = cambios[:60]
    return r


@server.tool()
def tekla_comparar() -> dict[str, Any]:
    """Compara, sin tocar nada, el perfil de cada pieza de Tekla Structures con la sección que tiene ahora su miembro en TSD."""
    return _comparar(aplicar=False)


@server.tool()
def tekla_tsd_a_structures() -> dict[str, Any]:
    """Devuelve a Tekla Structures las secciones dimensionadas en TSD: cambia el perfil de cada pieza enlazada por su equivalente
    y da el peso antes y después. Usa el enlace que dejó tekla_a_tsd."""
    return _comparar(aplicar=True)


# --------------------------------------------------------------------------- #
# Armado de hormigón y losa nervada
# --------------------------------------------------------------------------- #
def _carpeta_modelo() -> Path:
    return _ruta_enlace().parent


def _todas_las_piezas() -> list[dict[str, Any]]:
    return _ts("listar_piezas", limite=100000)["piezas"]


@server.tool()
def ts_crear_armado(grupos: list[dict[str, Any]], borrar: bool = False, padres: list[int] | None = None) -> dict[str, Any]:
    """Inserta grupos de barras en Tekla. grupo = {padre: id de pieza, nombre, clase, grado (el del catálogo de Tekla, p. ej.
    "B500SD" o "A615-60"), tamano ("12" o "#16"),
    radio, forma: [[x,y,z]...] (polilínea de la primera barra), reparto?: [dx,dy,dz] hasta la última, separacion? |
    numero?, gancho?: "135"|"90"}. Los nombres llevan el prefijo ARM_; borrar=True borra antes las ARM_ (todas o las de
    `padres`)."""
    return _ts("crear_armado", grupos=grupos, borrar=borrar or None, padres=padres)


@server.tool()
def ts_riostras(perfil: str = "400*300", material: str = "C25/30", cota: float | None = None) -> dict[str, Any]:
    """Vigas de riostra (perfil canto*ancho) entre los pies de pilar alineados, en las dos direcciones: cada pilar con
    el siguiente de su misma X o su misma Y. Cara superior a la cota de los pies (o `cota`). En zona sísmica las normas
    piden atar las zapatas aisladas; en TSD, marcar en las zapatas el deslizamiento impedido."""
    piezas = _todas_las_piezas()
    zmin = min(p["inicio"][2] for p in piezas if p.get("tipo") == "pilar")
    pies = sorted({(round(p["inicio"][0]), round(p["inicio"][1])) for p in piezas
                   if p.get("tipo") == "pilar" and abs(p["inicio"][2] - zmin) < 1})
    z = zmin if cota is None else cota
    hechas = {(tuple(p["inicio"][:2]), tuple(p["fin"][:2])) for p in piezas if str(p.get("nombre", "")).startswith("RIOSTRA")}
    nuevas = []
    for eje in (0, 1):
        otros = sorted({q[1 - eje] for q in pies})
        for o in otros:
            fila = sorted(q for q in pies if q[1 - eje] == o)
            for a, b in zip(fila, fila[1:]):
                if ((a[0], a[1]), (b[0], b[1])) in hechas:
                    continue
                nuevas.append({"tipo": "viga", "inicio": [a[0], a[1], z], "fin": [b[0], b[1], z], "perfil": perfil,
                               "material": material, "nombre": "RIOSTRA", "clase": "8"})
    if not nuevas:
        return {"creadas": 0, "aviso": "no hay pares de pilares sin riostra"}
    return _ts("crear_piezas", piezas=nuevas)


# Herramientas de cálculo (paquete calculo_estructural, privado): se registran si está instalado.
try:
    importlib.import_module("calculo_estructural.herramientas_mcp")
except ModuleNotFoundError as exc:
    if not (exc.name or "").startswith("calculo_estructural"):
        raise


def main() -> None:
    server.run(transport="stdio")


if __name__ == "__main__":
    main()
