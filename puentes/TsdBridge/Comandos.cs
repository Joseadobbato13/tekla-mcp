// Comandos de Tekla Structural Designer. Geometría en mm; cargas en kN, kN/m y kN/m² (se convierten a N y mm, las internas de TSD).
using System.Text.Json.Nodes;
using TSD.API.Remoting;
using TSD.API.Remoting.Common;
using TSD.API.Remoting.Document;
using TSD.API.Remoting.Geometry;
using TSD.API.Remoting.Loading;
using TSD.API.Remoting.Loading.Create;
using TSD.API.Remoting.Materials;
using TSD.API.Remoting.Sections;
using TSD.API.Remoting.Solver;
using TSD.API.Remoting.Structure;
using TSD.API.Remoting.Structure.Create;
using TSD.API.Remoting.Structure.Design;
using TSD.API.Remoting.Structure.Validation;
using IModel = TSD.API.Remoting.Structure.IModel;

public class ErrorPuente : Exception { public ErrorPuente(string m) : base(m) { } }

public class Ctx
{
    public IApplication App; public IDocument Doc; public IModel Model; public CancellationToken ct;
    public IModel M => Model ?? throw new ErrorPuente("No hay ningún documento abierto en Structural Designer: usa tsd_nuevo o tsd_abrir.");
}

public static partial class Comandos
{
    // ------------------------------------------------------------------ utilidades
    static string Clave(string s) => new string((s ?? "").ToUpperInvariant().Where(c => !char.IsWhiteSpace(c)).ToArray());
    static double R(double v, int d = 3) => Math.Round(v, d);
    static JsonArray J(Point3D p) => new JsonArray(R(p.X, 1), R(p.Y, 1), R(p.Z, 1));
    static Point3D P(JsonNode t)
    {
        var a = t as JsonArray;
        if (a == null || a.Count < 3) throw new ErrorPuente("Un punto es [x, y, z] en mm; recibido: " + t?.ToJsonString());
        return new Point3D((double)a[0], (double)a[1], (double)a[2]);
    }
    static string ClaveP(Point3D p) => $"{Math.Round(p.X)}|{Math.Round(p.Y)}|{Math.Round(p.Z)}";

    static async Task<HeadCode> Norma(Ctx c) => (await c.M.GetSettingsAsync(c.ct)).DesignSettings.Value.HeadCode.Value;

    static Dictionary<string, ISection> _secciones; static HeadCode _seccionesNorma;
    static async Task<Dictionary<string, ISection>> Secciones(Ctx c)
    {
        var hc = await Norma(c);
        if (_secciones != null && _seccionesNorma == hc) return _secciones;
        var d = new Dictionary<string, ISection>();
        foreach (SectionGeometry geo in Enum.GetValues(typeof(SectionGeometry)))
        {
            if (geo == SectionGeometry.Unknown || geo.ToString().StartsWith("Concrete") || geo.ToString().StartsWith("Timber") || geo == SectionGeometry.Westok || geo == SectionGeometry.IPlated || geo == SectionGeometry.ColdRolled) continue;
            IEnumerable<SectionGroup> grupos;
            try { grupos = await c.M.SectionFactory.GetSectionGroupsAsync(hc, geo, c.ct); } catch { continue; }
            foreach (var g in grupos)
            {
                try { foreach (var s in await c.M.SectionFactory.GetNonParametricSectionsAsync(hc, g, null, c.ct)) d.TryAdd(Clave(s.LongName), s); } catch { }
            }
        }
        _secciones = d; _seccionesNorma = hc;
        return d;
    }

    static async Task<Dictionary<int, IConstructionPoint>> Puntos(Ctx c) => (await c.M.GetConstructionPointsAsync(null, c.ct)).ToDictionary(p => p.Index);

    /// <summary>Devuelve los puntos de construcción de esas coordenadas, creando los que falten.</summary>
    static async Task<Dictionary<string, IConstructionPoint>> AsegurarPuntos(Ctx c, IEnumerable<Point3D> pts)
    {
        var mapa = new Dictionary<string, IConstructionPoint>();
        foreach (var p in (await Puntos(c)).Values) mapa[ClaveP(p.Coordinates.Value)] = p;
        var faltan = pts.GroupBy(ClaveP).Where(g => !mapa.ContainsKey(g.Key)).Select(g => g.First()).ToList();
        if (faltan.Count > 0)
        {
            var nuevos = await c.M.CreateEntityAsync(faltan.Select(p => (EntityParams)CubicalPointParams.Create(p)), c.ct);
            foreach (var p in nuevos.Cast<IConstructionPoint>()) mapa[ClaveP(p.Coordinates.Value)] = p;
        }
        return mapa;
    }

    static async Task AsegurarNiveles(Ctx c, IEnumerable<double> zs)
    {
        var hay = (await c.M.GetLevelsAsync(null, c.ct)).Select(l => Math.Round(l.Level.Value)).ToHashSet();
        var faltan = zs.Select(z => Math.Round(z)).Distinct().Where(z => !hay.Contains(z)).OrderBy(z => z).ToList();
        if (faltan.Count > 0) await c.M.CreateEntityAsync(faltan.Select(z => (EntityParams)HorizontalConstructionPlaneParams.Create(z)), c.ct);
    }

    static string Seccion(IElementSection es) => (es as IMemberSection)?.PhysicalSection.Value?.LongName;

    static async Task<ILoadcase> Caso(Ctx c, JsonNode t, List<ILoadcase> casos = null)
    {
        casos ??= (await c.M.GetLoadcasesAsync(null, c.ct)).ToList();
        if (t == null) throw new ErrorPuente("Falta «caso».");
        ILoadcase r = null;
        if (t.GetValueKind() == System.Text.Json.JsonValueKind.Number) r = casos.FirstOrDefault(x => x.ReferenceIndex == (int)t || x.Index == (int)t);
        else
        {
            var s = Clave((string)t);
            r = casos.FirstOrDefault(x => Clave(x.Name) == s) ?? casos.FirstOrDefault(x => Clave(x.Type.Value.ToString()) == s) ?? casos.FirstOrDefault(x => Clave(x.Name).Contains(s));
        }
        return r ?? throw new ErrorPuente("No encuentro el caso de carga «" + t + "». Hay: " + string.Join(", ", casos.Select(x => x.Name + " (" + x.Type.Value + ")")));
    }

    static T Enumerado<T>(JsonNode t, T def) where T : struct
    {
        if (t == null) return def;
        if (Enum.TryParse<T>(((string)t).Trim(), true, out var v)) return v;
        throw new ErrorPuente("Valor «" + t + "» no válido; opciones: " + string.Join(", ", Enum.GetNames(typeof(T))));
    }

    // ------------------------------------------------------------------ documento
    public static async Task<JsonNode> nuevo(Ctx c, JsonObject a)
    {
        var doc = await c.App.CreateDocumentAsync(false, c.ct);
        var m = await doc.GetModelAsync(c.ct);
        var st = await m.GetSettingsAsync(c.ct);
        return new JsonObject { ["norma"] = st.DesignSettings.Value.HeadCode.Value.ToString(), ["unidades"] = st.UnitSettings.Value.SystemType.Value.ToString() };
    }

    public static async Task<JsonNode> abrir(Ctx c, JsonObject a)
    {
        var ruta = (string)a["ruta"];
        if (!File.Exists(ruta)) throw new ErrorPuente("No existe " + ruta);
        var doc = await c.App.OpenDocumentAsync(ruta, false, c.ct);
        return new JsonObject { ["ruta"] = doc.Path };
    }

    public static async Task<JsonNode> guardar(Ctx c, JsonObject a)
    {
        c.M.ToString();
        var ruta = (string)a["ruta"] ?? c.Doc.Path;
        if (string.IsNullOrWhiteSpace(ruta)) throw new ErrorPuente("El documento no se ha guardado nunca: pasa «ruta» (.tsmd).");
        Directory.CreateDirectory(Path.GetDirectoryName(ruta));
        // La API solo tiene SaveToAsync, que guarda una COPIA: el documento abierto sigue con su nombre (o sin ruta, y
        // entonces «guardar» sin ruta fallaba). «Guardar como»: copia, cerrar sin preguntar (ya está guardado) y abrir
        // la copia, que pasa a ser el documento de trabajo.
        await c.Doc.SaveToAsync(ruta, false, c.ct);
        bool como = !string.Equals(Path.GetFullPath(ruta), string.IsNullOrEmpty(c.Doc.Path) ? "" : Path.GetFullPath(c.Doc.Path), StringComparison.OrdinalIgnoreCase);
        string abierto = c.Doc.Path;
        if (como && (bool?)a["solo_copia"] != true)
        {
            await c.Doc.CloseAsync(true, c.ct);
            abierto = (await c.App.OpenDocumentAsync(ruta, false, c.ct)).Path;
        }
        return new JsonObject { ["ruta"] = ruta, ["bytes"] = File.Exists(ruta) ? new FileInfo(ruta).Length : 0, ["documento_abierto"] = abierto };
    }

    public static async Task<JsonNode> resumen(Ctx c, JsonObject a)
    {
        var m = c.M;
        var st = await m.GetSettingsAsync(c.ct);
        var o = new JsonObject { ["documento"] = c.Doc.Path, ["norma"] = st.DesignSettings.Value.HeadCode.Value.ToString() };
        o["niveles"] = new JsonArray((await m.GetLevelsAsync(null, c.ct)).OrderBy(l => l.Level.Value).Select(l => (JsonNode)new JsonObject { ["indice"] = l.Index, ["nombre"] = l.Name, ["z"] = R(l.Level.Value, 1) }).ToArray());
        foreach (var (nombre, tipo) in new[] { ("miembros", EntityType.Member), ("losas", EntityType.SlabItem), ("muros", EntityType.StructuralWall), ("apoyos", EntityType.Support), ("casos", EntityType.Loadcase), ("combinaciones", EntityType.Combination) })
            o[nombre] = (await m.GetEntityCollectionAsync(tipo, c.ct)).Count;
        return o;
    }

    public static async Task<JsonNode> niveles(Ctx c, JsonObject a)
    {
        if (a["crear"] is JsonArray zs) await AsegurarNiveles(c, zs.Select(z => (double)z));
        return new JsonArray((await c.M.GetLevelsAsync(null, c.ct)).OrderBy(l => l.Level.Value).Select(l => (JsonNode)new JsonObject { ["indice"] = l.Index, ["nombre"] = l.Name, ["z"] = R(l.Level.Value, 1), ["es_planta"] = l.IsFloor.Value }).ToArray());
    }

    // ------------------------------------------------------------------ catálogos
    public static async Task<JsonNode> secciones(Ctx c, JsonObject a)
    {
        var d = await Secciones(c);
        var b = Clave((string)a["buscar"]);
        var l = d.Values.Select(s => s.LongName).Where(n => b.Length == 0 || Clave(n).Contains(b)).ToList();
        if ((bool?)a["todas"] == true) return new JsonArray(l.Select(n => (JsonNode)n).ToArray());
        int lim = (int?)a["limite"] ?? 80;
        if (b.Length == 0) return new JsonObject { ["total"] = l.Count, ["familias"] = new JsonArray(l.Select(n => new string(n.TakeWhile(ch => !char.IsDigit(ch)).ToArray()).Trim()).Distinct().OrderBy(x => x).Select(x => (JsonNode)x).ToArray()), ["nota"] = "Pasa «buscar» (p. ej. 'HE 2' o 'IPE') para ver nombres." };
        return new JsonObject { ["total"] = l.Count, ["secciones"] = new JsonArray(l.Take(lim).Select(n => (JsonNode)n).ToArray()) };
    }

    public static async Task<JsonNode> materiales(Ctx c, JsonObject a)
    {
        var hc = await Norma(c);
        var o = new JsonObject { ["norma"] = hc.ToString() };
        foreach (var t in new[] { MaterialType.Steel, MaterialType.Concrete })
            o[t == MaterialType.Steel ? "acero" : "hormigon"] = new JsonArray((await c.M.MaterialFactory.GetMaterialsAsync(hc, t, c.ct)).Select(x => (JsonNode)x.Name).ToArray());
        return o;
    }

    // ------------------------------------------------------------------ miembros
    /// <summary>miembros: [{tipo: pilar|viga|riostra, inicio, fin, seccion?, material?, autodiseno?, hormigon?:{canto, ancho}}]</summary>
    public static async Task<JsonNode> crear_miembros(Ctx c, JsonObject a)
    {
        var m = c.M;
        var lista = (a["miembros"] as JsonArray)?.Select(x => x.AsObject()).ToList() ?? throw new ErrorPuente("Falta «miembros» (lista).");
        if (lista.Count == 0) return new JsonObject { ["creados"] = 0 };
        var hc = await Norma(c);
        var todos = lista.SelectMany(o => new[] { P(o["inicio"]), P(o["fin"]) }).ToList();
        if ((bool?)a["crear_niveles"] != false) await AsegurarNiveles(c, todos.Select(p => p.Z));
        var pts = await AsegurarPuntos(c, todos);
        Dictionary<string, ISection> secs = lista.Any(o => o["seccion"] != null) ? await Secciones(c) : null;
        var aceros = (await m.MaterialFactory.GetMaterialsAsync(hc, MaterialType.Steel, c.ct)).ToList();
        var hormigones = (await m.MaterialFactory.GetMaterialsAsync(hc, MaterialType.Concrete, c.ct)).ToList();
        var juegos = new Dictionary<string, IMemberAttributeSet>();
        var pars = new List<EntityParams>(); var idx = new List<int>(); var errores = new JsonArray();
        for (int i = 0; i < lista.Count; i++)
        {
            var o = lista[i];
            try
            {
                var tipo = ((string)o["tipo"] ?? "viga").ToLowerInvariant();
                var mt = tipo == "pilar" ? MemberType.Column : tipo == "riostra" ? MemberType.Brace : tipo == "viga" ? MemberType.Beam : throw new ErrorPuente("tipo «" + tipo + "» no válido (pilar, viga, riostra)");
                var h = o["hormigon"] as JsonObject;
                // Hormigón: por defecto autodiseño = TSD calcula el armado (con false solo comprueba el armado mínimo y
                // todo sale «Fail»); la sección rectangular se respeta.
                bool auto = (bool?)o["autodiseno"] ?? (h != null || (o["seccion"] == null));
                var ext = ((string)o["extremos"])?.ToLowerInvariant();
                var k = $"{mt}|{(string)o["seccion"]}|{(string)o["material"]}|{auto}|{h?.ToJsonString()}|{ext}";
                if (!juegos.TryGetValue(k, out var js))
                {
                    js = await m.CreateMemberAttributeSetAsync(MemberAttributeSetParams.Create(mt, h != null ? MaterialType.Concrete : MaterialType.Steel, h != null ? MemberFabrication.Reinforced : MemberFabrication.Rolled), c.ct);
                    var ms = js.ElementSection.Value as IMemberSection;
                    if (h != null)
                        ms.PhysicalSection.Value = await m.SectionFactory.GetParametricRectangularSectionAsync(MaterialType.Concrete, (double)h["canto"], (double)h["ancho"], c.ct);
                    else if (o["seccion"] != null)
                    {
                        if (!secs.TryGetValue(Clave((string)o["seccion"]), out var sec)) throw new ErrorPuente("la sección «" + o["seccion"] + "» no está en el catálogo de TSD (mira tsd_secciones)");
                        ms.PhysicalSection.Value = sec;
                    }
                    {
                        var nomMat = (string)o["material"];
                        var catMat = h != null ? hormigones : aceros;
                        // Sin material: C25/30 o S275 JR si la norma los tiene; si no (ACI/AISC), el de por defecto de la norma.
                        var mat = nomMat != null
                            ? catMat.FirstOrDefault(x => Clave(x.Name) == Clave(nomMat)) ?? throw new ErrorPuente("material «" + nomMat + "» no está en TSD (mira tsd_materiales)")
                            : catMat.FirstOrDefault(x => Clave(x.Name) == Clave(h != null ? "C25/30" : "S275 JR"))
                              ?? await m.MaterialFactory.GetDefaultMaterialAsync(hc, h != null ? MaterialType.Concrete : MaterialType.Steel, c.ct);
                        js.Material.Value = mat;
                    }
                    js.AutoDesign.Value = auto;
                    if (ext != null) { var dof = ext.StartsWith("emp") ? Empotrado : Articulado; js.StartReleases.Value.DegreeOfFreedom.Value = dof; js.EndReleases.Value.DegreeOfFreedom.Value = dof; }
                    await js.UpdateAsync(c.ct);
                    juegos[k] = js;
                }
                pars.Add(MemberParams.Create(new[] { pts[ClaveP(P(o["inicio"]))], pts[ClaveP(P(o["fin"]))] }, js));
                idx.Add(i);
            }
            catch (Exception e) { errores.Add(new JsonObject { ["i"] = i, ["error"] = e.Message }); }
        }
        var creados = new JsonArray();
        if (pars.Count > 0)
        {
            var r = (await m.CreateEntityAsync(pars, c.ct)).Cast<IMember>().ToList();
            for (int j = 0; j < r.Count; j++) creados.Add(new JsonObject { ["i"] = idx[j], ["indice"] = r[j].Index, ["id"] = r[j].Id.ToString(), ["nombre"] = r[j].Name });
        }
        return new JsonObject { ["creados"] = creados.Count, ["errores"] = errores, ["miembros"] = creados };
    }

    static async Task<JsonObject> InfoMiembro(Ctx c, IMember x, Dictionary<int, IConstructionPoint> pts)
    {
        var d = x.Data.Value;
        var nodos = x.MemberNodes.Value.Select(n => n.Value.ConstructionPointIndex.Value).ToList();
        var o = new JsonObject { ["indice"] = x.Index, ["id"] = x.Id.ToString(), ["nombre"] = x.Name, ["tipo"] = d.MemberType.Value.ToString(), ["material"] = d.MaterialType.Value.ToString(), ["autodiseno"] = d.AutoDesign.Value };
        if (nodos.Count > 0 && pts.TryGetValue(nodos[0], out var p0)) o["inicio"] = J(p0.Coordinates.Value);
        if (nodos.Count > 1 && pts.TryGetValue(nodos[^1], out var p1)) o["fin"] = J(p1.Coordinates.Value);
        var vanos = new JsonArray(); double peor = 0; string estado = null;
        foreach (var s in await x.GetSpanAsync(null, c.ct))
        {
            var v = new JsonObject { ["vano"] = s.Index, ["longitud"] = R(s.Length.Value, 1), ["seccion"] = Seccion(s.ElementSection.Value), ["grado"] = s.Material.Value?.Name };
            foreach (var kv in s.CheckResults.Value)
            {
                var ch = kv.Value.Value; var st = ch.CheckStatus.Value;
                if (st == CheckStatus.Unknown || st == CheckStatus.NotRequired || st == CheckStatus.NotApplicable) continue;
                v["estado_" + kv.Key.ToString().ToLowerInvariant()] = st.ToString();
                v["ratio_" + kv.Key.ToString().ToLowerInvariant()] = R(ch.UtilizationRatio.Value);
                if (ch.UtilizationRatio.Value >= peor) { peor = ch.UtilizationRatio.Value; estado = st.ToString(); }
                if (st == CheckStatus.Fail) estado = "Fail";
            }
            vanos.Add(v);
        }
        o["seccion"] = vanos.Count > 0 ? (string)vanos[0]["seccion"] : null;
        if (estado != null) { o["estado"] = estado; o["ratio"] = R(peor); }
        if (vanos.Count > 1 || (bool?)null == true) o["vanos"] = vanos; else if (vanos.Count == 1) { o["grado"] = (string)vanos[0]["grado"]; o["longitud"] = (double)vanos[0]["longitud"]; }
        return o;
    }

    public static async Task<JsonNode> listar_miembros(Ctx c, JsonObject a)
    {
        var pts = await Puntos(c);
        IEnumerable<int> indices = (a["indices"] as JsonArray)?.Select(x => (int)x).ToList();
        var mem = (await c.M.GetMembersAsync(indices, c.ct)).ToList();
        var tipo = (string)a["tipo"];
        if (tipo != null) { var mt = tipo.ToLowerInvariant() == "pilar" ? MemberType.Column : tipo.ToLowerInvariant() == "riostra" ? MemberType.Brace : MemberType.Beam; mem = mem.Where(x => x.Data.Value.MemberType.Value == mt).ToList(); }
        int lim = (int?)a["limite"] ?? 300;
        var arr = new JsonArray();
        foreach (var x in mem.Take(lim)) arr.Add(await InfoMiembro(c, x, pts));
        return new JsonObject { ["total"] = mem.Count, ["miembros"] = arr };
    }

    /// <summary>cambios: [{indice, seccion?, autodiseno?}]</summary>
    public static async Task<JsonNode> modificar_miembros(Ctx c, JsonObject a)
    {
        var cambios = (a["cambios"] as JsonArray)?.Select(x => x.AsObject()).ToList() ?? throw new ErrorPuente("Falta «cambios».");
        var secs = await Secciones(c);
        var mem = (await c.M.GetMembersAsync(cambios.Select(x => (int)x["indice"]).ToList(), c.ct)).ToDictionary(x => x.Index);
        int n = 0; var errores = new JsonArray();
        foreach (var o in cambios)
        {
            try
            {
                var x = mem[(int)o["indice"]];
                if (o["autodiseno"] != null) { x.Data.Value.AutoDesign.Value = (bool)o["autodiseno"]; await x.UpdateAsync(c.ct); }
                if (o["seccion"] != null)
                {
                    if (!secs.TryGetValue(Clave((string)o["seccion"]), out var sec)) throw new ErrorPuente("sección «" + o["seccion"] + "» no está en TSD");
                    foreach (var s in await x.GetSpanAsync(null, c.ct)) { ((IMemberSection)s.ElementSection.Value).PhysicalSection.Value = sec; await s.UpdateAsync(c.ct); }
                }
                n++;
            }
            catch (Exception e) { errores.Add(new JsonObject { ["indice"] = o["indice"]?.DeepClone(), ["error"] = e.Message.Split('\n')[0] }); }
        }
        return new JsonObject { ["modificados"] = n, ["errores"] = errores };
    }

    /// <summary>losas: [{contorno: [[x,y,z],...], espesor}]</summary>
    public static async Task<JsonNode> crear_losas(Ctx c, JsonObject a)
    {
        var m = c.M;
        var lista = (a["losas"] as JsonArray)?.Select(x => x.AsObject()).ToList() ?? throw new ErrorPuente("Falta «losas».");
        var todos = lista.SelectMany(o => o["contorno"].AsArray().Select(P)).ToList();
        await AsegurarNiveles(c, todos.Select(p => p.Z));
        var pts = await AsegurarPuntos(c, todos);
        var creadas = new JsonArray(); var errores = new JsonArray(); int i = 0;
        foreach (var o in lista)
        {
            try
            {
                var js = await m.CreateSlabItemAttributeSetAsync(SlabItemAttributeSetParams.General(), c.ct);
                // Por defecto el juego nace «General», de aluminio y con reparto unidireccional: el peso sale con 27 kN/m³
                // y la carga va a una sola pareja de vigas. Se pone losa de hormigón sobre vigas, bidireccional.
                var sd = js.SlabData.Value;
                var tipoLosa = ((string)o["tipo"] ?? (string)a["tipo"] ?? "OnBeams");
                if (sd.SlabType.IsApplicable && Enum.TryParse<SlabType>(tipoLosa, true, out var st) && sd.SlabType.ValidValues.Contains(st) && sd.SlabType.Value != st)
                { sd.SlabType.Value = st; await js.UpdateAsync(c.ct); sd = js.SlabData.Value; }
                var nomMat = (string)o["material"] ?? (string)a["material"];
                if (sd.Material.IsApplicable)
                {
                    var mats = sd.Material.ValidValues.Where(x => x != null).ToList();
                    var mat = (nomMat != null ? mats.FirstOrDefault(x => Clave(x.Name) == Clave(nomMat)) : null)
                              ?? mats.FirstOrDefault(x => x.Type == MaterialType.Concrete && x.Name.Contains("3500"))
                              ?? mats.FirstOrDefault(x => x.Type == MaterialType.Concrete);
                    if (mat != null && sd.Material.Value?.Name != mat.Name) sd.Material.Value = mat;
                }
                var reparto = ((string)o["reparto"] ?? (string)a["reparto"] ?? "TwoWay").ToLowerInvariant();
                var dec = reparto.StartsWith("uni") || reparto == "oneway" ? DecompositionType.OneWay : DecompositionType.TwoWay;
                if (sd.DecompositionType.IsApplicable && sd.DecompositionType.ValidValues.Contains(dec) && sd.DecompositionType.Value != dec) sd.DecompositionType.Value = dec;
                if (o["espesor"] != null) sd.Depth.Value = (double)o["espesor"];
                await js.UpdateAsync(c.ct);
                var r = (await m.CreateEntityAsync(new EntityParams[] { SlabItemParams.ForceNewSlab(o["contorno"].AsArray().Select(p => pts[ClaveP(P(p))]), js) }, c.ct)).ToList();
                var si = r.OfType<ISlabItem>().FirstOrDefault();
                creadas.Add(new JsonObject { ["i"] = i, ["indice"] = si?.Index ?? r.FirstOrDefault()?.Index, ["losa"] = si?.SlabIndex.Value });
            }
            catch (Exception e) { errores.Add(new JsonObject { ["i"] = i, ["error"] = string.Join(" | ", e.Message.Split('\n').Where(l => !l.TrimStart().StartsWith("at ")).Take(3)) }); }
            i++;
        }
        return new JsonObject { ["creadas"] = creadas.Count, ["errores"] = errores, ["losas"] = creadas };
    }

    public static async Task<JsonNode> borrar(Ctx c, JsonObject a)
    {
        var m = c.M; var l = new List<IEntity>();
        if ((bool?)a["todo"] == true)
        {
            l.AddRange(await m.GetSlabItemsAsync(null, c.ct)); l.AddRange(await m.GetMembersAsync(null, c.ct)); l.AddRange(await m.GetStructuralWallsAsync(null, c.ct));
        }
        else
        {
            if (a["miembros"] is JsonArray mi && mi.Count > 0) l.AddRange(await m.GetMembersAsync(mi.Select(x => (int)x).ToList(), c.ct));
            if (a["losas"] is JsonArray lo && lo.Count > 0) l.AddRange(await m.GetSlabItemsAsync(lo.Select(x => (int)x).ToList(), c.ct));
        }
        if (l.Count == 0) throw new ErrorPuente("Nada que borrar: pasa «miembros», «losas» (índices) o todo=true.");
        await m.RemoveEntityAsync(l, c.ct);
        return new JsonObject { ["borrados"] = l.Count };
    }

    // ------------------------------------------------------------------ cargas
    public static async Task<JsonNode> casos(Ctx c, JsonObject a)
    {
        var m = c.M;
        if (a["crear"] is JsonArray nuevos)
            foreach (var n in nuevos.Select(x => x.AsObject()))
            {
                var js = await m.CreateLoadcaseAttributeSetAsync(c.ct);
                js.Type.Value = Enumerado(n["tipo"], LoadcaseType.Dead);
                if (n["nombre"] != null) js.UserName.Value = (string)n["nombre"];
                var lc = (await m.CreateEntityAsync(new EntityParams[] { LoadcaseParams.Create(js, null) }, c.ct)).Cast<ILoadcase>().First();
                try { var tp = Enumerado(n["tipo"], LoadcaseType.Dead); if (lc.Type.Value != tp) lc.Type.Value = tp; if (n["nombre"] != null) lc.UserName.Value = (string)n["nombre"]; await lc.UpdateAsync(c.ct); } catch { }
            }
        var o = new JsonObject();
        var arr = new JsonArray();
        foreach (var l in await m.GetLoadcasesAsync(null, c.ct))
        {
            int nc = 0; try { nc = (await l.GetLoadsAsync(null, c.ct)).Count(); } catch { }
            arr.Add(new JsonObject { ["indice"] = l.Index, ["ref"] = l.ReferenceIndex, ["nombre"] = l.Name, ["tipo"] = l.Type.Value.ToString(), ["id"] = l.Id.ToString(), ["cargas"] = nc });
        }
        o["casos"] = arr;
        var cb = new JsonArray();
        foreach (var x in await m.GetCombinationsAsync(null, c.ct))
            cb.Add(new JsonObject { ["indice"] = x.Index, ["nombre"] = x.Name, ["clase"] = x.CombinationClass.Value.ToString(), ["resistencia"] = x.IsStrength.Value, ["servicio"] = x.IsService.Value, ["activa"] = x.IsActive.Value, ["id"] = x.Id.ToString(), ["casos"] = x.LoadcaseFactors.Count });
        o["combinaciones"] = cb;
        return o;
    }

    /// <summary>cargas: [{caso, tipo: lineal|nodo|losa, ...}]. lineal: miembro (índice), valor kN/m (positivo = hacia abajo), direccion X|Y|Z.
    /// nodo: punto [x,y,z], fx, fy, fz en kN (ejes globales, fz negativo = hacia abajo). losa: losa (índice de losa), valor kN/m² (positivo = hacia abajo).</summary>
    public static async Task<JsonNode> cargas(Ctx c, JsonObject a)
    {
        var m = c.M;
        var lista = (a["cargas"] as JsonArray)?.Select(x => x.AsObject()).ToList() ?? throw new ErrorPuente("Falta «cargas» (lista).");
        var todosCasos = (await m.GetLoadcasesAsync(null, c.ct)).ToList();
        var porCaso = new Dictionary<int, (ILoadcase lc, List<LoadParams> ps)>();
        var errores = new JsonArray(); int i = 0;
        var ptsNodo = lista.Where(o => ((string)o["tipo"] ?? "lineal") == "nodo").Select(o => P(o["punto"])).ToList();
        var pts = ptsNodo.Count > 0 ? await AsegurarPuntos(c, ptsNodo) : null;
        Dictionary<int, ISlab> losas = null;
        foreach (var o in lista)
        {
            try
            {
                var lc = await Caso(c, o["caso"], todosCasos);
                if (!porCaso.TryGetValue(lc.Index, out var g)) porCaso[lc.Index] = g = (lc, new List<LoadParams>());
                var tipo = ((string)o["tipo"] ?? "lineal").ToLowerInvariant();
                if (tipo == "lineal")
                {
                    var dir = ((string)o["direccion"] ?? "Z").ToUpperInvariant();
                    var d = dir == "X" ? MemberLoadParams.LoadDirectionGlobal.X : dir == "Y" ? MemberLoadParams.LoadDirectionGlobal.Y : MemberLoadParams.LoadDirectionGlobal.Z;
                    var vano = new MemberSpanInfo((int)o["miembro"], (int?)o["vano"] ?? 0);
                    if (o["largo"] != null)   // parcial: desde (mm desde el inicio del vano) y largo (mm)
                        g.ps.Add(MemberUniformlyDistributedLoadParams.Global(vano, (double)o["valor"], (double?)o["desde"] ?? 0.0, (double)o["largo"], d, MemberLoadParams.ApplicableMeasuring.AlongElement));
                    else
                        g.ps.Add(MemberFullUniformlyDistributedLoadParams.Global(vano, (double)o["valor"], d, MemberLoadParams.ApplicableMeasuring.AlongElement));
                }
                else if (tipo == "nodo")
                    g.ps.Add(NodalLoadParams.Force(pts[ClaveP(P(o["punto"]))].Index, ((double?)o["fx"] ?? 0) * 1000, ((double?)o["fy"] ?? 0) * 1000, ((double?)o["fz"] ?? 0) * 1000));
                else if (tipo == "losa")
                {
                    losas ??= (await m.GetSlabsAsync(null, c.ct)).ToDictionary(x => x.Index);
                    if (!losas.TryGetValue((int)o["losa"], out var sl)) throw new ErrorPuente("no existe la losa " + o["losa"]);
                    g.ps.Add(SlabLoadParams.AlongSlabNormal(sl, (double)o["valor"] / 1000.0));
                }
                else throw new ErrorPuente("tipo de carga «" + tipo + "» no válido (lineal, nodo, losa)");
            }
            catch (Exception e) { errores.Add(new JsonObject { ["i"] = i, ["error"] = e.Message.Split('\n')[0] }); }
            i++;
        }
        int n = 0;
        foreach (var g in porCaso.Values)
        {
            if (g.ps.Count == 0) continue;
            try { n += (await g.lc.CreateLoadAsync(g.ps, c.ct)).Count(); }
            catch (Exception e) { errores.Add(new JsonObject { ["caso"] = g.lc.Name, ["error"] = string.Join(" | ", e.Message.Split('\n').Where(l => !l.TrimStart().StartsWith("at ")).Skip(1).Take(2)) }); }
        }
        return new JsonObject { ["creadas"] = n, ["errores"] = errores };
    }

    /// <summary>nombre, factores: [{caso, resistencia, servicio}], peso_propio (true por defecto), peso_propio_factor
    /// (por defecto, el de la carga muerta de factores, o 1).</summary>
    public static async Task<JsonNode> crear_combinacion(Ctx c, JsonObject a)
    {
        var m = c.M;
        var js = await m.CreateCombinationAttributeSetAsync(c.ct);
        if (a["nombre"] != null) js.UserName.Value = (string)a["nombre"];
        var cb = (await m.CreateEntityAsync(new EntityParams[] { CombinationParams.Create(js, null, (bool?)a["peso_propio"] != false) }, c.ct)).Cast<ICombination>().First();

        // Factores pedidos, por id de caso.
        var pedidos = new Dictionary<Guid, (double res, double? serv)>();
        double? factorMuerta = null;
        foreach (var f in (a["factores"] as JsonArray ?? new JsonArray()).Select(x => x.AsObject()))
        {
            var lc = await Caso(c, f["caso"]);
            double res = (double?)f["resistencia"] ?? 1.0;
            pedidos[lc.Id] = (res, (double?)f["servicio"]);
            if (factorMuerta == null && lc.Type.Value == LoadcaseType.Dead) factorMuerta = res;
        }
        double fPeso = (double?)a["peso_propio_factor"] ?? factorMuerta ?? 1.0;

        var ya = new HashSet<Guid>();
        for (int k = 0; k < cb.LoadcaseFactors.Count; k++) ya.Add((await cb.GetLoadcaseAsync(k, c.ct)).Id);
        var fs = new List<LoadcaseFactorsParams>();
        foreach (var kv in pedidos.Where(kv => !ya.Contains(kv.Key)))
        {
            var p = LoadcaseFactorsParams.Create(kv.Key);
            p.StrengthFactor = kv.Value.res; p.ServiceFactor = kv.Value.serv ?? 1.0;
            fs.Add(p);
        }
        if (fs.Count > 0) await cb.AddLoadcasesAsync(fs, c.ct);
        cb = (await m.GetCombinationsAsync(new[] { cb.Index }, c.ct)).First();

        // 1) Tipo de factorización de la norma. El juego de atributos lo ignora y nace en Ec (Eurocódigo); con ACI el
        //    diseño de hormigón no usa combinaciones Ec («NotRequired»). Cambiarlo en la combinación REESCRIBE todos los
        //    factores con los de la norma (1,2 D, 1,6 L, 1,0 E, sin signo): por eso los factores se ponen después.
        var hc = await Norma(c);
        if ((hc == HeadCode.UnitedStatesAisc || hc == HeadCode.NeutralUs || hc == HeadCode.Aisc) && cb.FactoringType.Value != FactoringType.Lrfd)
        {
            cb.FactoringType.Value = FactoringType.Lrfd; await cb.UpdateAsync(c.ct);
            cb = (await m.GetCombinationsAsync(new[] { cb.Index }, c.ct)).First();
        }
        // 2) Todos los factores, explícitos. El peso propio (y el de losa) toma el de la carga muerta, no el de la norma
        //    (antes entraba con 1,35 también en las combinaciones 0,9 CM).
        for (int k = 0; k < cb.LoadcaseFactors.Count; k++)
        {
            var f = cb.LoadcaseFactors[k].Value; var lc = await cb.GetLoadcaseAsync(k, c.ct);
            var t = lc.Type.Value;
            if (pedidos.TryGetValue(lc.Id, out var pf))
            {
                f.StrengthFactor.Value = pf.res;
                if (pf.serv != null) f.ServiceFactor.Value = pf.serv.Value;
            }
            else if (t == LoadcaseType.SelfWeight || t == LoadcaseType.SlabDry || t == LoadcaseType.SlabWet)
            {
                f.StrengthFactor.Value = fPeso; f.ServiceFactor.Value = 1.0;
            }
        }
        if (a["nombre"] != null) cb.UserName.Value = (string)a["nombre"];
        await cb.UpdateAsync(c.ct);
        cb = (await m.GetCombinationsAsync(new[] { cb.Index }, c.ct)).First();
        // Se leen después de guardar y recargar (leídos antes daban los valores viejos).
        var detalle = new JsonArray();
        for (int k = 0; k < cb.LoadcaseFactors.Count; k++)
        {
            var f = cb.LoadcaseFactors[k].Value; var lc = await cb.GetLoadcaseAsync(k, c.ct);
            detalle.Add(new JsonObject { ["caso"] = lc.Name, ["resistencia"] = R(f.StrengthFactor.Value), ["servicio"] = R(f.ServiceFactor.Value) });
        }
        return new JsonObject
        {
            ["indice"] = cb.Index, ["nombre"] = cb.Name, ["casos"] = cb.LoadcaseFactors.Count, ["id"] = cb.Id.ToString(),
            ["factorizacion"] = cb.FactoringType.Value.ToString(), ["clase"] = cb.CombinationClass.Value.ToString(), ["factores"] = detalle,
        };
    }

    // ------------------------------------------------------------------ cálculo
    static string Txt(IErrorItem e)
    {
        string t = "", d = "";
        try { if (e.Text.IsApplicable) t = e.Text.Value ?? ""; } catch { }
        try { if (e.Description.IsApplicable) d = e.Description.Value ?? ""; } catch { }
        return (t + (d.Length > 0 && d != t ? " — " + d : "")).Trim();
    }

    static void Aplanar(IErrorItem e, List<string> l, int nivel = 0)
    {
        if (e == null) return;
        string niv = ""; try { niv = e.ErrorLevel.Value.ToString(); } catch { }
        var t = Txt(e);
        if (t.Length > 0 && nivel > 0 && (niv == "Warning" || niv == "Error")) l.Add(niv + ": " + t);
        try { foreach (var s in e.SubErrors) Aplanar(s.Value, l, nivel + 1); } catch { }
    }

    const DegreeOfFreedom Empotrado = DegreeOfFreedom.Fx | DegreeOfFreedom.Fy | DegreeOfFreedom.Fz | DegreeOfFreedom.Mx | DegreeOfFreedom.My | DegreeOfFreedom.Mz;
    const DegreeOfFreedom Articulado = DegreeOfFreedom.Fx | DegreeOfFreedom.Fy | DegreeOfFreedom.Fz | DegreeOfFreedom.Mx;

    /// <summary>fijacion: empotrado | articulado, para todos los apoyos (o los de «puntos»).</summary>
    public static async Task<JsonNode> apoyos(Ctx c, JsonObject a)
    {
        var sups = (await c.M.GetSupportsAsync(null, c.ct)).ToList();
        var fij = ((string)a["fijacion"])?.ToLowerInvariant();
        int n = 0;
        if (fij != null)
        {
            var dof = fij.StartsWith("emp") ? (DegreeOfFreedom.Fx | DegreeOfFreedom.Fy | DegreeOfFreedom.Fz | DegreeOfFreedom.Mx | DegreeOfFreedom.My | DegreeOfFreedom.Mz) : (DegreeOfFreedom.Fx | DegreeOfFreedom.Fy | DegreeOfFreedom.Fz);
            HashSet<string> solo = (a["puntos"] as JsonArray)?.Select(p => ClaveP(P(p))).ToHashSet();
            foreach (var s in sups)
            {
                var v = s.Coordinates.Value;
                if (solo != null && !solo.Contains(ClaveP(new Point3D(v.X, v.Y, v.Z)))) continue;
                s.Data.Value.DegreeOfFreedom.Value = dof; await s.UpdateAsync(c.ct); n++;
            }
            sups = (await c.M.GetSupportsAsync(null, c.ct)).ToList();
        }
        return new JsonObject { ["modificados"] = n, ["apoyos"] = new JsonArray(sups.Select(s => (JsonNode)new JsonObject { ["indice"] = s.Index, ["punto"] = new JsonArray(R(s.Coordinates.Value.X, 1), R(s.Coordinates.Value.Y, 1), R(s.Coordinates.Value.Z, 1)), ["fijo"] = s.Data.Value.DegreeOfFreedom.Value.ToString() }).ToArray()) };
    }

    public static async Task<JsonNode> validar(Ctx c, JsonObject a)
    {
        await c.M.ValidateAsync(c.ct);
        var v = await c.M.GetValidationDataAsync(c.ct);
        var l = new List<string>();
        Aplanar(v.ModelValidationErrors.Value, l); Aplanar(v.PreAnalysisValidationErrors.Value, l); Aplanar(v.AnalysisGeneralValidationErrors.Value, l);
        return new JsonObject { ["estado"] = v.OverallStatus.Value.ToString(), ["avisos"] = new JsonArray(l.Distinct().Take(40).Select(x => (JsonNode)x).ToArray()) };
    }

    /// <summary>analisis (true), diseno: acero|hormigon|todo|no, tipo: gravity|full.</summary>
    public static async Task<JsonNode> calcular(Ctx c, JsonObject a)
    {
        var m = c.M;
        var o = new JsonObject();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if ((await m.GetEntityCollectionAsync(EntityType.Combination, c.ct)).Count == 0) throw new ErrorPuente("No hay combinaciones: crea al menos una con tsd_crear_combinacion antes de calcular.");
        if ((bool?)a["analisis"] != false) await m.RunAnalyseAllStaticAsync(false, c.ct);
        var dis = ((string)a["diseno"] ?? "acero").ToLowerInvariant();
        if (dis != "no")
        {
            var sub = dis == "hormigon" ? DesignSubject.Concrete : dis == "todo" ? DesignSubject.All : DesignSubject.Steel;
            var tipo = ((string)a["tipo"] ?? "gravity").ToLowerInvariant() == "full" ? DesignType.Full : DesignType.Gravity;
            await m.RunDesignAsync(tipo, sub, c.ct);
            var dc = await m.GetDesignConditionAsync(c.ct);
            o["diseno"] = dc.GetStatus(tipo, sub).ToString(); o["resultado_diseno"] = dc.GetResult(tipo, sub).ToString();
        }
        o["segundos"] = R(sw.Elapsed.TotalSeconds, 1);
        var val = await m.GetValidationDataAsync(c.ct); o["validacion"] = val.OverallStatus.Value.ToString();
        var errs = new List<string>();
        try { foreach (var e in await m.GetSolverErrorsAsync(new[] { AnalysisType.FirstOrderLinear }, c.ct)) Aplanar(e, errs, 0); } catch { }
        var graves = errs.Where(x => !x.Contains("no está en equilibrio") && !x.Contains("(valor =")).Distinct().Take(12).ToList();
        if (graves.Count > 0) o["avisos_analisis"] = new JsonArray(graves.Select(x => (JsonNode)x).ToArray());
        o["resumen"] = (await resultados(c, new JsonObject { ["solo_resumen"] = true }))["resumen"]?.DeepClone();
        return o;
    }

    public static async Task<JsonNode> resultados(Ctx c, JsonObject a)
    {
        var pts = await Puntos(c);
        var mem = (await c.M.GetMembersAsync(null, c.ct)).ToList();
        var arr = new JsonArray(); var cuenta = new SortedDictionary<string, int>(); double max = 0; string peor = null;
        foreach (var x in mem)
        {
            var o = await InfoMiembro(c, x, pts);
            var e = (string)o["estado"] ?? "SinComprobar";
            cuenta[e] = cuenta.TryGetValue(e, out var n) ? n + 1 : 1;
            var r = (double?)o["ratio"] ?? 0;
            if (r > max) { max = r; peor = (string)o["nombre"]; }
            arr.Add(o);
        }
        var res = new JsonObject { ["miembros"] = mem.Count, ["estados"] = new JsonObject(cuenta.Select(kv => new KeyValuePair<string, JsonNode>(kv.Key, kv.Value))), ["ratio_max"] = R(max), ["peor"] = peor };
        if ((bool?)a["solo_resumen"] == true) return new JsonObject { ["resumen"] = res };
        if ((bool?)a["solo_fallos"] == true) arr = new JsonArray(arr.Where(x => (string)x["estado"] == "Fail").Select(x => x.DeepClone()).ToArray());
        return new JsonObject { ["resumen"] = res, ["miembros"] = arr };
    }

    /// <summary>Reacciones en la base de cada pilar/miembro apoyado para un caso o combinación (kN, kNm).</summary>
    public static async Task<JsonNode> reacciones(Ctx c, JsonObject a)
    {
        var m = c.M;
        Guid id; string nombre;
        if (a["caso"] != null) { var lc = await Caso(c, a["caso"]); id = lc.Id; nombre = lc.Name; }
        else
        {
            var cbs = (await m.GetCombinationsAsync(null, c.ct)).ToList();
            if (cbs.Count == 0) throw new ErrorPuente("No hay combinaciones.");
            var cb = a["combinacion"] == null ? cbs[0] : cbs.FirstOrDefault(x => x.Index == (int)a["combinacion"]) ?? throw new ErrorPuente("No existe la combinación " + a["combinacion"]);
            id = cb.Id; nombre = cb.Name;
        }
        var apoyos = (await m.GetSupportsAsync(null, c.ct)).Select(s => s.ConstructionPointIndex.Value).ToHashSet();
        var pts = await Puntos(c);
        var arr = new JsonArray(); double total = 0;
        foreach (var x in await m.GetMembersAsync(null, c.ct))
        {
            var nodos = x.MemberNodes.Value.Select(n => n.Value.ConstructionPointIndex.Value).ToList();
            var spans = (await x.GetSpanAsync(null, c.ct)).ToList();
            for (int e = 0; e < 2; e++)
            {
                var np = e == 0 ? nodos[0] : nodos[^1];
                if (!apoyos.Contains(np)) continue;
                var sp = e == 0 ? spans[0] : spans[^1];
                try
                {
                    foreach (var f in await sp.GetSupportReactionAsync(e, AnalysisType.FirstOrderLinear, id, false, c.ct))
                    {
                        if (Math.Abs(f.Fx) + Math.Abs(f.Fy) + Math.Abs(f.Fz) + Math.Abs(f.Mx) + Math.Abs(f.My) + Math.Abs(f.Mz) < 1e-6) continue;
                        arr.Add(new JsonObject { ["miembro"] = x.Name, ["punto"] = J(pts[np].Coordinates.Value), ["fx"] = R(f.Fx / 1000, 2), ["fy"] = R(f.Fy / 1000, 2), ["fz"] = R(f.Fz / 1000, 2), ["mx"] = R(f.Mx / 1e6, 2), ["my"] = R(f.My / 1e6, 2), ["mz"] = R(f.Mz / 1e6, 2) });
                        total += f.Fz / 1000;
                    }
                }
                catch (Exception ex) { arr.Add(new JsonObject { ["miembro"] = x.Name, ["error"] = ex.Message.Split('\n')[0] }); }
            }
        }
        return new JsonObject { ["carga"] = nombre, ["suma_fz_kN"] = R(total, 2), ["reacciones"] = arr };
    }
}
