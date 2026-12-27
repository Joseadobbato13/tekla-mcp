# Tekla MCP

[![Tekla MCP on Glama](https://glama.ai/mcp/servers/Joseadobbato13/tekla-mcp/badges/score.svg)](https://glama.ai/mcp/servers/Joseadobbato13/tekla-mcp) [![Listed on mcpservers.org](https://mcpservers.org/badge.svg)](https://mcpservers.org/servers/joseadobbato13/tekla-mcp)

Servidor [MCP](https://modelcontextprotocol.io) que conecta un asistente de IA (Claude o cualquier otro cliente MCP)
con **Tekla Structures** y **Tekla Structural Designer** abiertos en tu equipo: modelar, calcular, dimensionar y
pasar el modelo de un programa al otro, todo en una conversación.

> *English:* MCP server that lets Claude drive Tekla Structures (modelling and detailing) and Tekla Structural Designer
> (analysis and design) running on your Windows machine, and round-trip the model between them. Tool names and
> messages are in Spanish; Claude understands them in any language. See [the English summary](#english-summary).

![Del modelo al dimensionado en una conversación](docs/img/portada.png)

```
Tú: Modela un edificio de oficinas de 4 plantas, 3 x 3 vanos de 8 y 7,5 m, pilares HEB300, losa de 20 cm y
    hueco de escalera en el vano central. Pásalo a Structural Designer, carga 2 kN/m² de muertas y 3 de uso,
    dimensiona el acero con Eurocódigo y devuelve los perfiles a Structures. ¿Cuánto acero nos ahorramos?

Claude: ts_edificio → tekla_a_tsd → tsd_cargas → tsd_crear_combinacion → tsd_calcular → tekla_tsd_a_structures
```

![Demo: modelar, elegir la norma, calcular y devolver los perfiles](docs/img/demo.gif)

## Qué hace

- **Modela en Tekla Structures**: rejillas, pilares, vigas, riostras, losas con huecos, zapatas, uniones del catálogo,
  armado (grupos de barras), pesos, IFC, informes y capturas. O un edificio de pórticos completo con una sola orden.
- **Calcula en Tekla Structural Designer**: miembros, losas, apoyos, casos y combinaciones, cargas (en losa, en barra,
  en nudo), análisis, dimensionado de acero y hormigón, armado calculado, zapatas aisladas y reacciones.
- **Pregunta la norma**: ningún documento de cálculo se crea sin decir con qué norma. Trae Eurocódigo, Reino Unido y
  ACI/AISC, y [se pueden añadir otras](#la-norma-de-cálculo).
- **Une los dos programas**: `tekla_a_tsd` crea en Structural Designer el mismo modelo con el perfil y el material
  equivalentes de su catálogo (y recuerda qué pieza es qué miembro); `tekla_tsd_a_structures` devuelve a Structures los
  perfiles dimensionados y te dice el peso antes y después; `tekla_comparar` enseña las diferencias sin tocar nada.
- **Lo que no tenga herramienta**: `ts_ejecutar_csharp` y `tsd_ejecutar_csharp` compilan y ejecutan C# contra la API
  abierta, con el modelo ya conectado.

Probado con Tekla Structures 2026 (SP5) y Tekla Structural Designer 2026 (26.2), con Eurocódigo y con ACI 318 / AISC.

## Cómo funciona

![Arquitectura](docs/img/arquitectura.png)

```
Claude ── stdio ──> tekla_mcp/server.py ──> puentes/TeklaBridge (.NET Framework 4.8) ──> Open API de Tekla Structures
                                         └─> puentes/TsdBridge   (.NET 8)              ──> API de Structural Designer
```

Cada programa tiene su **puente**: un proceso hijo en C# que habla JSON por líneas con el servidor y llama a la API del
programa abierto. Hacen falta dos porque las dos API viven en mundos distintos: la de Tekla Structures solo existe en
.NET Framework (y el canal lleva la versión exacta del programa en el nombre, así que se compila contra las DLL de tu
instalación, no contra el paquete NuGet), y la de Structural Designer es gRPC sobre .NET moderno. Si un puente se
cae o el programa se reinicia, el servidor lo vuelve a levantar solo.

## Instalación

Necesitas Windows, Tekla Structures y/o Tekla Structural Designer con licencia, el
[SDK de .NET 8](https://dotnet.microsoft.com/download) o superior, Python 3.10+ y [uv](https://docs.astral.sh/uv/).

```powershell
git clone https://github.com/Joseadobbato13/tekla-mcp
cd tekla-mcp
.\compilar.ps1
```

`compilar.ps1` compila los dos puentes contra tu instalación y crea el entorno de Python. Si Tekla está en otra
ruta: `.\compilar.ps1 -TeklaBin "D:\Tekla Structures\2026.0\bin" -TsdApiDir "D:\...\Structural Designer 2026\tools\ExportingFireCheckDataToUDA"`.
Si solo tienes uno de los dos programas, compila ese puente y avisa del otro.

Da de alta el servidor en Claude Code (cambia la ruta por la tuya):

```powershell
claude mcp add tekla -s user -- "C:\ruta\a\tekla-mcp\.venv\Scripts\python.exe" -m tekla_mcp.server
```

En Claude Desktop, en `claude_desktop_config.json`:

```json
{
  "mcpServers": {
    "tekla": {
      "command": "C:\\ruta\\a\\tekla-mcp\\.venv\\Scripts\\python.exe",
      "args": ["-m", "tekla_mcp.server"]
    }
  }
}
```

Abre Tekla Structures **con un modelo** (la Open API no conecta en la pantalla de inicio) y/o Structural Designer, y
pide a Claude que empiece por `tekla_estado`. Tras actualizar Tekla a otro Service Pack, vuelve a lanzar
`compilar.ps1`.

## Herramientas

Unidades: geometría en mm, pesos en kg, cargas en kN, kN/m y kN/m² (las de gravedad, positivas hacia abajo).

| Grupo | Herramientas |
|---|---|
| General | `tekla_estado` |
| Structures: modelo | `ts_abrir_app`, `ts_nuevo_modelo`, `ts_abrir_modelo`, `ts_guardar` |
| Structures: modelar | `ts_edificio`, `ts_rejilla`, `ts_leer_rejilla`, `ts_crear_piezas`, `ts_crear_losas`, `ts_crear_huecos`, `ts_crear_union`, `ts_riostras`, `ts_modificar_piezas`, `ts_borrar` |
| Structures: armado | `ts_crear_armado` |
| Structures: consultar y sacar | `ts_listar_piezas`, `ts_listar_componentes`, `ts_pesos`, `ts_perfiles`, `ts_materiales`, `ts_exportar_ifc`, `ts_informe`, `ts_plantillas_informe`, `ts_captura` |
| Structural Designer: documento | `tsd_abrir_app`, `tsd_norma_por_defecto`, `tsd_nuevo`, `tsd_abrir`, `tsd_guardar`, `tsd_niveles` |
| Structural Designer: modelo | `tsd_crear_miembros`, `tsd_crear_losas`, `tsd_modificar_miembros`, `tsd_apoyos`, `tsd_borrar`, `tsd_listar_miembros`, `tsd_secciones`, `tsd_materiales` |
| Structural Designer: cálculo | `tsd_casos`, `tsd_cargas`, `tsd_crear_combinacion`, `tsd_validar`, `tsd_calcular`, `tsd_resultados`, `tsd_armado`, `tsd_zapatas`, `tsd_reacciones`, `tsd_captura` |
| Entre los dos | `tekla_a_tsd`, `tekla_comparar`, `tekla_tsd_a_structures` |
| Código libre | `ts_ejecutar_csharp`, `tsd_ejecutar_csharp` |

Cada herramienta lleva su descripción completa (parámetros, unidades, qué hacer después): Claude la lee al conectar.

### La norma de cálculo

`tsd_nuevo` y `tekla_a_tsd` piden siempre la norma del proyecto: `eurocodigo`, `uk` o `aci`. Structural Designer decide
la norma de un documento al crearlo y la API no puede cambiarla después, así que si el programa está configurado con
otra, el servidor no crea nada y explica cómo cambiarla con `tsd_norma_por_defecto`.

Para usar otra norma de las que trae Structural Designer, apunta la variable de entorno `TEKLA_MCP_NORMAS` a un JSON con
su nombre corto y los dos valores que TSD guarda en su archivo de ajustes (`DefaultHeadCode` y `SectionDefaultsCountry`):

```json
{ "minorma": ["DefaultHeadCode", "SectionDefaultsCountry"] }
```

### El ciclo completo

1. **Modelar** en Structures: `ts_edificio` para pórticos regulares o `ts_crear_piezas` pieza a pieza.
2. **`tekla_a_tsd`** crea el mismo modelo en Structural Designer. Busca para cada perfil su equivalente en el catálogo
   de TSD (los que no existen van en autodiseño), el material de igual o menor resistencia en la norma del documento,
   recorta las vigas que sobresalen de su último apoyo (en TSD serían voladizos sin esfuerzos) y guarda la
   correspondencia pieza ↔ miembro en `<modelo>\tekla_mcp_enlace.json`.
3. **Cargas y combinaciones**: `tsd_cargas` y `tsd_crear_combinacion`.
4. **`tsd_calcular`** analiza y dimensiona. Si avisa de mecanismo, faltan arriostramientos o empotramientos
   (`tsd_apoyos`).
5. **`tekla_tsd_a_structures`** cambia en Structures el perfil de cada pieza por el dimensionado y da el peso antes y
   después. TSD fusiona vigas colineales al calcular y les cambia el índice: el enlace las encuentra por geometría.

Nada se guarda solo: `ts_guardar` y `tsd_guardar`.

### Ejemplo listo para ejecutar

[`examples/demo_edificio.py`](examples/demo_edificio.py) hace el ciclo entero sin pasar por Claude (llama a las
herramientas como funciones de Python), sobre un edificio de oficinas de acero de 4 plantas, y guarda capturas de los
dos programas:

```powershell
.venv\Scripts\python.exe examples\demo_edificio.py capturas
```

Sirve para comprobar la instalación y como plantilla para tus propios guiones.

## Lo que hay que saber de las API

Casi nada de lo que hace falta para automatizar Tekla está en la documentación: las unidades internas de TSD, que la
norma de un documento no se puede cambiar por la API, que el armado de Structures exige `double` en listas sin tipo,
que la primera conexión fallida deja el canal roto para todo el proceso... Todo eso está en
[docs/NOTAS_API.md](docs/NOTAS_API.md). Te ahorra días aunque no uses este servidor.

## Pruebas

```powershell
.venv\Scripts\python.exe -m pytest -q
```

Las pruebas de geometría, perfiles, ajustes y reconexión no necesitan Tekla. Las de `test_en_vivo.py` se saltan solas
si el programa no está abierto; la del ciclo de TSD solo corre con `TEKLA_MCP_EN_VIVO_TSD=1`, porque abre un
documento nuevo.

## Seguridad

El servidor actúa sobre los programas abiertos en tu equipo con tu licencia y tu sesión: puede crear, modificar y
borrar piezas. `ts_ejecutar_csharp` y `tsd_ejecutar_csharp` compilan y ejecutan el código que reciban. Úsalo con un
cliente MCP que te pida permiso para cada herramienta que modifica, o revisa lo que va a hacer antes de aceptarlo, y
guarda una copia del modelo antes de cambios grandes. El servidor no envía nada a ningún sitio: solo habla por stdio
con el cliente y por tuberías locales con los puentes.

## Limitaciones

- Solo Windows (Tekla también).
- Structural Designer no deja fijar la norma de un documento por la API: `tsd_norma_por_defecto` cambia la de los
  documentos nuevos, con TSD cerrado.
- La API de Structural Designer no dimensiona zapatas: se crean con `tsd_zapatas` y se pulsa «Diseñar bases de
  zapata» en el programa.
- Hormigón: secciones rectangulares; los huecos de losa y los muros todavía no pasan a Structural Designer.

## Licencia

[GNU AGPL v3.0](LICENSE) o posterior. Puedes usarlo, estudiarlo, cambiarlo y redistribuirlo; si distribuyes una
versión modificada o la ofreces como servicio en red, tienes que publicar su código con la misma licencia.

Tekla, Tekla Structures y Tekla Structural Designer son marcas de Trimble Inc. Este proyecto no está afiliado a
Trimble ni cuenta con su respaldo; necesitas tus propias licencias de los programas.

## Autoría

Desarrollado por **BIM Specialists** (J. Adobbato y A. Rangel).

## English summary

**Tekla MCP** is a Model Context Protocol server for Windows that connects Claude (or any MCP client) to a running
**Tekla Structures** and **Tekla Structural Designer**. It exposes 54 tools to model (grids, members, slabs, openings,
connections, rebar, whole steel frame buildings in one call), analyse and design (loads, combinations, analysis, steel
and concrete design, isolated footings, reactions), and round-trip the model between both programs: `tekla_a_tsd`
builds the analysis model with matching sections and materials, and `tekla_tsd_a_structures` writes the designed
sections back to Structures and reports the steel weight before and after. The design code is never assumed: creating an
analysis document always requires it (Eurocode, UK or ACI/AISC built in, others via `TEKLA_MCP_NORMAS`). Two small .NET bridges talk to each
program's API (Tekla Structures needs .NET Framework 4.8; TSD uses gRPC on .NET 8). Install with `.\compilar.ps1`,
register `python -m tekla_mcp.server` in your MCP client, open Tekla with a model and ask Claude to start with
`tekla_estado`. Hard-won API notes in [docs/NOTAS_API.md](docs/NOTAS_API.md). Licensed under AGPL-3.0-or-later.
Not affiliated with Trimble.

Developed by **BIM Specialists** (J. Adobbato & A. Rangel).
