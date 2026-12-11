# Notas de las API de Tekla

Lo que hubo que averiguar para que el servidor funcione con Tekla Structures 2026 (SP5) y Tekla Structural Designer
2026 (26.2). Casi nada de esto está en la documentación oficial: sale de probar contra los programas abiertos. Si
trabajas con estas API aunque no uses este servidor, aquí te ahorras unos cuantos días.


### Tekla Structures
- Cliente obligatoriamente net48 x64; DLL de la instalación con `Private=false` y `AssemblyResolve` a `bin\` y `bin\Net48Runtime\`.
  El NuGet `Tekla.Structures.Model` 2026.0.* es de otra compilación y no conecta con la SP5.
- Rejilla: `CoordinateX/Y` son distancias relativas, `CoordinateZ` cotas absolutas.
- `ContourPlate.Type` es de solo lectura.
- IFC: solo funciona la sobrecarga de 10 parámetros de `Operation.CreateIFC4ExportFromAll` (con `IFCExportVersionEnum`), que
  también sirve para IFC2x3. `CreateIFC2x3Export` y la sobrecarga corta devuelven false.
- Las uniones 144 y 1004 se insertan con la configuración Construction Modeling.
- `eval`: compila con el `csc.dll` del SDK de .NET (no hay Roslyn dentro del puente para no chocar con las DLL de Tekla).
- Capturas: `PrintWindow` devuelve la vista 3D antigua; hay que traer la ventana al frente y copiar de pantalla.

### Tekla Structural Designer
- Unidades internas mm y N: kN/m = N/mm tal cual; kN x1000; kN/m2 /1000. Carga lineal Z positiva = hacia abajo. Comprobado con reacciones.
- Los juegos de atributos de miembro y de losa necesitan `UpdateAsync` para que la sección/espesor se apliquen; los de caso de
  carga y combinación no lo tienen (nombre y tipo se ponen en la entidad ya creada y `UpdateAsync` ahí).
- Hay que fijar el material siempre: el de por defecto puede salir un grado de tubo (S460 NH) y el dimensionado falla.
- `CombinationParams.Create(set, null, true)` ya mete el peso propio: no añadirlo otra vez.
- Catálogo: Westok/IPlated/ColdRolled repiten nombres de sección y dan secciones inválidas; se excluyen y gana el primer nombre.
- Vigas articuladas y pilares articulados en la base = mecanismo ante carga lateral o con diafragma: el diseño da «Failed».
  El aviso sale en `avisos_analisis`. Se arregla con `tsd_apoyos(fijacion="empotrado")` o riostras.
- `IErrorItem.Text/Description` pueden ser no aplicables: comprobar `IsApplicable` antes de leer `Value`.
- Los errores de TSD traen trazas enormes: el puente las recorta.
- Existe `Model.ImportCxl(FileStream)` (integración nativa), sin usar.
- **Al calcular, TSD fusiona vigas colineales en una viga continua con índice nuevo.** No fiarse del índice guardado:
  `geometria.py` busca el miembro y el vano que contienen cada pieza.
- Armado: `IMember.GetReinforcementAsync` -> en vigas `LongitudinalBarSchedulingGroups` (Zone, Position, EdgeIndex = vano) y
  `LinkSchedulingGroups`; en pilares solo `LongitudinalBarGroups` y `LinkGroups`.
- Qué gobierna: `GetCalculationsAsync(CheckResultType.Static, summaryTablesOnly: false)` da la memoria como árbol de tablas;
  las líneas «... utilization ratio» / «... resistance ratio» llevan el aprovechamiento. Con `true` solo salen los
  resúmenes, sin ratios. Los textos están en inglés (Eurocódigo): con ACI hay que revisar el filtro.
- Un diálogo modal de TSD (p. ej. «documento guardado automáticamente» tras un corte) deja la API sin contestar.
- **La norma del documento no se puede fijar por la API** (`IDesignSettings.HeadCode` es de solo lectura). Sale de
  `<DefaultHeadCode>` del archivo de la configuración activa
  (`%LOCALAPPDATA%\Trimble\Tekla Structural Designer\<versión>\Settings\<ActiveSettingsName de Manager.xml>.xml`), que
  `tsd_norma_por_defecto` cambia con TSD cerrado. ACI 318 / AISC es `UnitedStatesAisc`.
- Con `UnitedStatesAisc` el hormigón se llama «2500 psi» ... «8000 psi» y el acero «A36-36», «A992-50»...
  `MaterialFactory.GetMaterialsAsync(headCode, ...)` deja consultar el catálogo de cualquier norma sin cambiar el documento.
- Zapatas: `CreatePadBaseAttributeSetAsync` + `IsolatedFoundationParams.Create(pilar, juego)` (con el **pilar**; con el
  apoyo falla). En el juego no deja poner la forma rectangular («currently not allowed»): se cambia en la zapata creada.
  Asignar una propiedad no aplicable, aunque sea al mismo valor, da esa misma excepción. **No hay orden para
  dimensionarlas**: `RunDesignAsync` (cualquier tipo y materia) no las toca; hay que pulsar «Design Foundations».
- `IAnalysis3DResults.GetDriftCheckAsync` existe (derivas): sin usar todavía.
- **Combinaciones con ACI:** `ICombination.FactoringType` nace en `Ec` aunque el documento sea ACI; con `Ec` el diseño de
  hormigón las ignora (`CheckResults` = `NotRequired`, todo «sin comprobar» aunque `RunDesignAsync` diga «Pass»). Hay que
  poner `Lrfd` (`crear_combinacion` ya lo hace). `CombinationClass` (Gravity/Lateral) la pone TSD sola.
- **Armado de hormigón:** con `IMember.Data.AutoDesign = false` TSD solo comprueba el armado mínimo (2 Ø 9,5) y todo
  falla; con `true` arma y respeta la sección. Caso de sismo: tipo `SeismicElf` (`Seismic` no existe); admite cargas en nudo.
- Con ACI el armado viene en pulgadas: barras Ø 9,5 mm (3/8"), grado «Gr. 60». Los textos de comprobación siguen en inglés
  («Tension steel utilization ratio», «Moment resistance ratio»): el filtro de `tsd_armado` los reconoce.
- **Pasar una combinación a `Lrfd` reescribe todos sus factores** con los de la norma (1,2 D, 1,6 L, 1,0 E, sin signo):
  los factores se fijan después (`cb.LoadcaseFactors[k].Value.StrengthFactor.Value = x`, `UpdateAsync`) y se leen tras
  recargar. El peso propio (SelfWeight, SlabDry) se añade con 1,35: ponerle el de la carga muerta.
- **Diámetros de armado:** los rangos vienen del archivo de configuración (`ConcreteBeam/Reinforcement`,
  `ConcreteColumn/ReinforcementLayout`, ...). La española fija Ø12 = mín = máx; con ACI TSD lo convierte a #3 y arma todo
  con #3. `ajustes_tsd.barras_aci` (desde `tsd_norma_por_defecto("aci")`). IDs en
  `ProgramData\Tekla\Structural\Structural Designer\Database\26.0\Reinforcement.db` (SQLite).
- **Recubrimientos:** por vano en `IMemberSpan.Data` (`NominalCoverBeamTopEdge/BottomEdge/SectionSide/Ends`; en los tramos de pilar solo
  `NominalCoverBeamTopEdge`, que pese al nombre es el recubrimiento del pilar: comprobado en la memoria); zapatas en `IsolatedFoundationData.BottomCover/SideCover/TopCover`.
  Por defecto: `<StructureDefaults><NominalCover*>` del archivo de configuración (`ajustes_tsd.recubrimientos_aci`).
- Cambiar la sección o los datos de un vano: modificar `s.ElementSection`/`s.Data` de cada `IMemberSpan`
  (`member.GetSpanAsync(null, ct)`) y `s.UpdateAsync` en cada uno; en el miembro no se aplica.
- **Liberaciones de extremo:** `span.StartReleases.Value.DegreeOfFreedom.Value` = grados FIJOS (flags). Rótula de giro
  mayor = quitar `My` (`Fx|Fy|Fz|Mx|Mz`); la propiedad `MajorRotationalStiffness.Type` no acepta `Release` y queda «n/a».
  TSD da poca rigidez a torsión a las vigas de hormigón: una L de vigas sin pilar en la esquina articulada en los dos
  extremos es un mecanismo.
- Desplazamientos nodales: `GetSolverModelsAsync([FirstOrderLinear])` → `GetResultsAsync` → `GetAnalysis3DAsync` →
  `GetNodalDisplacementsAsync(lc.Id, LoadingResultType.Base, null, ct)`; nudo ↔ punto con `ConstructionPoint.SolverNodeIndex`.
- La memoria de cálculo de los miembros marca estados por línea (`IReportTableLineItemStatus`, propiedad `Status`):
  así se ven los «Fail» que no son de aprovechamiento (límites de estribos, torsión, recubrimiento, viga de gran canto).
  Las zapatas no tienen `GetCalculationsAsync`.
- Zapatas: la cara inferior puede ser **malla** (`UseMeshWherePossible` en la configuración): entonces no hay barras en
  `BottomBarsInX/Y` sino en `BottomMeshes`, y en `GetBottomReinforcementAsync` `SizeOutside` es `IReinforcementMeshSize`
  (`GetDiameter/GetSpacing/GetAreaPerLength(dirección)`). «Top» es de verdad la cara superior.

- **Losas creadas por la API**: el juego `SlabItemAttributeSetParams.General()` nace tipo «General», material
  **Aluminium** y reparto **OneWay**: hay que poner `SlabType = OnBeams`, hormigón y `DecompositionType = TwoWay`
  (ahora lo hace `crear_losas`). Con ACI no hay tipos Rib/Waffle; la dirección del reparto unidireccional no está en la
  API. Para quitar una carga: `Model.RemoveEntityAsync(cargas)` (`lc.GetLoadsAsync([LoadType.Slab])`).
- Cargas lineales parciales: `MemberUniformlyDistributedLoadParams.Global(MemberSpanInfo(miembro, vano), q, desde,
  largo, dir, AlongElement)` (mm y N/mm). `tsd_cargas` lineal admite ahora `vano`, `desde` y `largo`.
- `IDocument` solo tiene `SaveToAsync` (copia): «Guardar como» = copia + `CloseAsync(true)` + `OpenDocumentAsync`.
- Combinaciones: `cb.LoadcaseFactors` se recorre como propiedades (`p.Value` es el `ILoadcaseFactors`); cambiar
  `StrengthFactor.Value` y `cb.UpdateAsync`.
- Zapatas: `IPadBaseData.SlidingInDir1/2Prevented` (riostras); la API no da su memoria de cálculo.

### Tekla Structures: armado
- `RebarGroup`/`SingleRebar`: `Spacings`, `OnPlaneOffsets` y `RadiusValues` son `ArrayList` y **tienen que llevar
  double** (`300.0`, no `300`): con un int, `Insert` lanza `InvalidCastException`.
- Grupo = polígono de la primera barra + polígono de la última; Tekla reparte entre ellos. `SPACING_TYPE_TARGET_SPACE`
  da separación ≤ la pedida. Las patas se dibujan en el propio polígono (dirección explícita), sin `RebarHookData`;
  los estribos sí con `HOOK_135_DEGREES`.
- El armado es **asociativo**: al modificar la pieza padre las barras se mueven/estiran con ella.
- Catálogo de barras: `rebar_database.inp` en la carpeta del modelo amplía el del entorno (se lee al abrir el modelo).
  El del entorno (`ProgramData\...\default\General\Shared\Profil`) solo se escribe como administrador.
- Materiales nuevos en el catálogo del modelo: `Tekla.Structures.Catalogs.MaterialItem` + `Insert()`.
- `ModuleManager.RebarModeling` dice si la licencia permite armado (Engineering: sí).
- Importador nativo TSD -> Tekla (Archivo → Importar → Tekla Structural Designer): no vale para detallar; su
  conversión de armado es un `.cnv` (`grado TSD=grado Tekla` y debajo, con tabulador, `#10=#10`).

### Puentes
- La API de Tekla deja el canal roto para todo el proceso si la primera conexión falla (puente arrancado antes de abrir
  el modelo). `server._structures` reinicia el puente y repite si Tekla está abierto y el puente dice que no hay modelo.
- Con TSD pasa lo mismo si el puente conecta mientras TSD carga (error vacío): `tsd_abrir_app` reinicia el puente y espera.

## Probado y sin probar
- `ts_nuevo_modelo`, `ts_abrir_modelo`, `ts_abrir_app`, `tsd_abrir`, `tsd_abrir_app` con TSD cerrado.
- `ts_guardar`: probado, funciona.
- `ts_informe`: no era la licencia. Tekla solo ve las plantillas de las carpetas del entorno y rol
  activos (`XS_SYSTEM`, `XS_FIRM`, `XS_PROJECT`, carpeta del modelo); con el rol Engineering no ve las de
  `Steel\Detailing` y `CreateReportFromAll` devuelve false. Ahora se copia la plantilla a la carpeta del modelo mientras
  se genera. Sin numerar el modelo las posiciones salen «P/0(?)».
- `crear_losas` con los valores nuevos por defecto (hormigón, sobre vigas, bidireccional): compilado, sin probar en vivo.
- `tsd_zapatas` probado entero: crear, pulsar en TSD (en español) **CIMENTACIONES → Diseño aislado →
  «Diseñar bases de zapata»** («Diseñar losas de cimentación» es para plateas) y leer. Tras dimensionar, TSD apaga el
  autodiseño de la zapata y la deja con el tamaño encontrado.
