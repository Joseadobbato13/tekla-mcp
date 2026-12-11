// Comandos de Tekla Structures. Unidades: milímetros y kilogramos (las nativas de Tekla).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using Tekla.Structures.Catalogs;
using Tekla.Structures.Geometry3d;
using Tekla.Structures.Model;
using Tekla.Structures.Model.Operations;
using TSMUI = Tekla.Structures.Model.UI;

public static partial class Comandos
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // ------------------------------------------------------------------ utilidades
    public static Model Modelo()
    {
        Model m;
        try { m = new Model(); if (!m.GetConnectionStatus()) m = null; }
        catch (Exception) { m = null; }
        if (m == null) throw new ErrorPuente("Tekla Structures no está abierto con un modelo (o es otra versión que la de " + Programa.TeklaBin + ").");
        return m;
    }

    static Point P(JToken t)
    {
        var a = t as JArray;
        if (a == null || a.Count < 2) throw new ErrorPuente("Un punto es [x, y, z] en mm; recibido: " + t);
        return new Point((double)a[0], (double)a[1], a.Count > 2 ? (double)a[2] : 0.0);
    }

    static JArray J(Point p) => new JArray(Math.Round(p.X, 2), Math.Round(p.Y, 2), Math.Round(p.Z, 2));

    static T Enumerado<T>(JToken t, T porDefecto) where T : struct
    {
        if (t == null || t.Type == JTokenType.Null) return porDefecto;
        if (Enum.TryParse<T>(((string)t).Trim(), true, out var v)) return v;
        throw new ErrorPuente("Valor «" + t + "» no válido; opciones: " + string.Join(", ", Enum.GetNames(typeof(T))));
    }

    static string TipoDe(Part p)
    {
        if (p is Beam b)
        {
            if (b.Type == Beam.BeamTypeEnum.COLUMN) return "pilar";
            if (b.Type == Beam.BeamTypeEnum.PANEL) return "panel";
            if (b.Type == Beam.BeamTypeEnum.PAD_FOOTING) return "zapata";
            if (b.Type == Beam.BeamTypeEnum.STRIP_FOOTING) return "zapata_corrida";
            var d = new Vector(b.EndPoint - b.StartPoint);
            double h = Math.Sqrt(d.X * d.X + d.Y * d.Y), v = Math.Abs(d.Z);
            if (h < 1.0 && v > 1.0) return "pilar";
            if (v > 0.05 * Math.Max(h, 1.0)) return "riostra";
            return "viga";
        }
        if (p is ContourPlate cp) return cp.Type == ContourPlate.ContourPlateTypeEnum.SLAB ? "losa" : "chapa";
        if (p is PolyBeam) return "poliviga";
        return p.GetType().Name.ToLowerInvariant();
    }

    static JObject Info(Part p, bool conPeso = true)
    {
        var o = new JObject
        {
            ["id"] = p.Identifier.ID,
            ["guid"] = p.Identifier.GUID.ToString(),
            ["tipo"] = TipoDe(p),
            ["nombre"] = p.Name,
            ["perfil"] = p.Profile.ProfileString,
            ["material"] = p.Material.MaterialString,
            ["clase"] = p.Class,
        };
        if (p is Beam b) { o["inicio"] = J(b.StartPoint); o["fin"] = J(b.EndPoint); }
        else if (p is ContourPlate cp) o["contorno"] = new JArray(cp.Contour.ContourPoints.Cast<ContourPoint>().Select(c => (JToken)J(c)));
        if (conPeso)
        {
            double w = 0, l = 0;
            if (p.GetReportProperty("WEIGHT", ref w)) o["peso_kg"] = Math.Round(w, 2);
            if (p.GetReportProperty("LENGTH", ref l)) o["longitud_mm"] = Math.Round(l, 1);
        }
        return o;
    }

    static List<Part> Todas(Model m)
    {
        var l = new List<Part>();
        var en = m.GetModelObjectSelector().GetAllObjectsWithType(new[] { typeof(Part) });
        while (en.MoveNext()) if (en.Current is Part p) l.Add(p);
        return l;
    }

    static ModelObject PorId(Model m, JToken t)
    {
        Tekla.Structures.Identifier id;
        if (t.Type == JTokenType.Integer) id = new Tekla.Structures.Identifier((int)t);
        else
        {
            var s = ((string)t).Trim();
            if (int.TryParse(s, out var n)) id = new Tekla.Structures.Identifier(n);
            else id = m.GetIdentifierByGUID(s);
        }
        var o = m.SelectModelObject(id);
        if (o == null) throw new ErrorPuente("No existe ningún objeto con id/guid " + t);
        return o;
    }

    /// <summary>Piezas por «ids» (id numérico o guid) o por filtro: tipo, nombre, perfil, material, clase (admiten * al final).</summary>
    static List<Part> Buscar(Model m, JObject a)
    {
        List<Part> l;
        if (a["ids"] is JArray ids && ids.Count > 0)
        {
            l = new List<Part>();
            foreach (var t in ids) { if (PorId(m, t) is Part p) l.Add(p); else throw new ErrorPuente("El objeto " + t + " no es una pieza."); }
        }
        else if ((bool?)a["seleccion"] == true)
        {
            l = new List<Part>();
            var en = new TSMUI.ModelObjectSelector().GetSelectedObjects();
            while (en.MoveNext()) if (en.Current is Part p) l.Add(p);
        }
        else l = Todas(m);
        Func<string, string, bool> casa = (valor, patron) =>
        {
            if (patron == null) return true;
            valor = (valor ?? "").ToUpperInvariant(); patron = patron.ToUpperInvariant();
            if (patron.EndsWith("*")) return valor.StartsWith(patron.TrimEnd('*'));
            if (patron.StartsWith("*")) return valor.EndsWith(patron.TrimStart('*'));
            return valor == patron;
        };
        string tipo = (string)a["tipo"], nombre = (string)a["nombre"], perfil = (string)a["perfil"], material = (string)a["material"], clase = (string)a["clase"];
        return l.Where(p => (tipo == null || TipoDe(p) == tipo.ToLowerInvariant()) && casa(p.Name, nombre) && casa(p.Profile.ProfileString, perfil)
                            && casa(p.Material.MaterialString, material) && casa(p.Class, clase)).ToList();
    }

    static void Posicion(Part p, JObject o, string tipo)
    {
        var pos = p.Position;
        if (tipo == "pilar") { pos.Depth = Position.DepthEnum.MIDDLE; pos.Plane = Position.PlaneEnum.MIDDLE; pos.Rotation = Position.RotationEnum.FRONT; }
        else if (tipo == "viga") { pos.Depth = Position.DepthEnum.BEHIND; pos.Plane = Position.PlaneEnum.MIDDLE; pos.Rotation = Position.RotationEnum.TOP; }
        else if (tipo == "losa") { pos.Depth = Position.DepthEnum.BEHIND; }
        else { pos.Depth = Position.DepthEnum.MIDDLE; pos.Plane = Position.PlaneEnum.MIDDLE; pos.Rotation = Position.RotationEnum.TOP; }
        var q = o["posicion"] as JObject;
        if (q != null)
        {
            pos.Depth = Enumerado(q["profundidad"], pos.Depth);
            pos.Plane = Enumerado(q["plano"], pos.Plane);
            pos.Rotation = Enumerado(q["giro"], pos.Rotation);
            if (q["desfase_profundidad"] != null) pos.DepthOffset = (double)q["desfase_profundidad"];
            if (q["desfase_plano"] != null) pos.PlaneOffset = (double)q["desfase_plano"];
            if (q["angulo"] != null) pos.RotationOffset = (double)q["angulo"];
        }
        p.Position = pos;
    }

    static void Udas(ModelObject p, JToken t)
    {
        if (!(t is JObject u)) return;
        foreach (var kv in u)
        {
            if (kv.Value.Type == JTokenType.Integer) p.SetUserProperty(kv.Key, (int)kv.Value);
            else if (kv.Value.Type == JTokenType.Float) p.SetUserProperty(kv.Key, (double)kv.Value);
            else p.SetUserProperty(kv.Key, (string)kv.Value);
        }
    }

    // ------------------------------------------------------------------ estado y modelo
    public static JToken estado(JObject a)
    {
        var o = new JObject { ["tekla_bin"] = Programa.TeklaBin, ["abierto"] = System.Diagnostics.Process.GetProcessesByName("TeklaStructures").Length > 0 };
        Model m;
        try { m = Modelo(); } catch (ErrorPuente e) { o["conectado"] = false; o["aviso"] = e.Message; return o; }
        o["conectado"] = true;
        var info = m.GetInfo();
        o["modelo"] = info.ModelName;
        o["carpeta"] = info.ModelPath;
        o["version"] = Tekla.Structures.TeklaStructuresInfo.GetCurrentProgramVersion();
        o["configuracion"] = Tekla.Structures.ModuleManager.Configuration.ToString();
        var sel = m.GetModelObjectSelector();
        o["piezas"] = sel.GetAllObjectsWithType(new[] { typeof(Part) }).GetSize();
        o["rejillas"] = sel.GetAllObjectsWithType(ModelObject.ModelObjectEnum.GRID).GetSize();
        o["componentes"] = sel.GetAllObjectsWithType(new[] { typeof(BaseComponent) }).GetSize();
        return o;
    }

    public static JToken guardar(JObject a)
    {
        Modelo();
        var ok = new ModelHandler().Save((string)a["comentario"] ?? "", "");
        if (!ok) throw new ErrorPuente("Tekla no ha guardado el modelo.");
        return new JObject { ["guardado"] = true };
    }

    public static JToken nuevo_modelo(JObject a)
    {
        var nombre = (string)a["nombre"]; var carpeta = (string)a["carpeta"] ?? @"C:\TeklaStructuresModels";
        if (string.IsNullOrWhiteSpace(nombre)) throw new ErrorPuente("Falta «nombre».");
        if (Directory.Exists(Path.Combine(carpeta, nombre))) throw new ErrorPuente("Ya existe " + Path.Combine(carpeta, nombre));
        var ok = new ModelHandler().CreateNewSingleUserModel(nombre, carpeta, (string)a["plantilla"] ?? "");
        if (!ok) throw new ErrorPuente("Tekla no ha creado el modelo (¿hay un modelo sin guardar o un diálogo abierto?).");
        return new JObject { ["carpeta"] = Path.Combine(carpeta, nombre) };
    }

    public static JToken abrir_modelo(JObject a)
    {
        var carpeta = (string)a["carpeta"];
        if (!Directory.Exists(carpeta)) throw new ErrorPuente("No existe la carpeta del modelo: " + carpeta);
        var ok = new ModelHandler().Open(carpeta, false);
        if (!ok) throw new ErrorPuente("Tekla no ha abierto " + carpeta);
        return new JObject { ["carpeta"] = carpeta };
    }

    // ------------------------------------------------------------------ rejilla
    static string Relativas(JArray abs)
    {
        var v = abs.Select(x => (double)x).ToList();
        var s = new List<string> { v[0].ToString("0.00", Inv) };
        for (int i = 1; i < v.Count; i++) s.Add((v[i] - v[i - 1]).ToString("0.00", Inv));
        return string.Join(" ", s);
    }

    /// <summary>xs, ys, zs = cotas ABSOLUTAS en mm. Tekla guarda X e Y como distancias relativas y Z absoluta.</summary>
    public static JToken rejilla(JObject a)
    {
        var m = Modelo();
        JArray xs = a["xs"] as JArray, ys = a["ys"] as JArray, zs = a["zs"] as JArray;
        if (xs == null || ys == null || zs == null || xs.Count == 0 || ys.Count == 0 || zs.Count == 0) throw new ErrorPuente("Hacen falta xs, ys y zs (listas de cotas absolutas en mm).");
        int borradas = 0;
        if ((bool?)a["reemplazar"] != false)
        {
            var en = m.GetModelObjectSelector().GetAllObjectsWithType(ModelObject.ModelObjectEnum.GRID);
            var viejas = new List<ModelObject>(); while (en.MoveNext()) viejas.Add(en.Current);
            foreach (var g0 in viejas) if (g0.Delete()) borradas++;
        }
        Func<JToken, int, Func<int, string>, string> etiquetas = (t, n, def) => t is JArray l ? string.Join(" ", l.Select(x => (string)x)) : string.Join(" ", Enumerable.Range(0, n).Select(def));
        var g = new Grid
        {
            Name = (string)a["nombre"] ?? "Rejilla",
            CoordinateX = Relativas(xs),
            CoordinateY = Relativas(ys),
            CoordinateZ = string.Join(" ", zs.Select(z => ((double)z).ToString("0.00", Inv))),
            LabelX = etiquetas(a["etiquetas_x"], xs.Count, i => (i + 1).ToString()),
            LabelY = etiquetas(a["etiquetas_y"], ys.Count, i => ((char)('A' + i % 26)).ToString()),
            LabelZ = etiquetas(a["etiquetas_z"], zs.Count, i => { var z = (double)zs[i]; return (z >= 0 ? "+" : "") + (z / 1000.0).ToString("0.00", Inv); }),
            ExtensionLeftX = 2000, ExtensionRightX = 2000, ExtensionLeftY = 2000, ExtensionRightY = 2000, ExtensionLeftZ = 2000, ExtensionRightZ = 2000,
            IsMagnetic = true,
        };
        if (!g.Insert()) throw new ErrorPuente("Tekla no ha insertado la rejilla.");
        m.CommitChanges();
        return new JObject { ["id"] = g.Identifier.ID, ["borradas"] = borradas, ["x"] = g.CoordinateX, ["y"] = g.CoordinateY, ["z"] = g.CoordinateZ };
    }

    public static JToken leer_rejilla(JObject a)
    {
        var m = Modelo();
        var r = new JArray();
        var en = m.GetModelObjectSelector().GetAllObjectsWithType(ModelObject.ModelObjectEnum.GRID);
        while (en.MoveNext())
        {
            var g = (Grid)en.Current;
            r.Add(new JObject { ["id"] = g.Identifier.ID, ["nombre"] = g.Name, ["x_relativas"] = g.CoordinateX, ["y_relativas"] = g.CoordinateY, ["z_absolutas"] = g.CoordinateZ,
                ["etiquetas_x"] = g.LabelX, ["etiquetas_y"] = g.LabelY, ["etiquetas_z"] = g.LabelZ });
        }
        return r;
    }

    // ------------------------------------------------------------------ piezas
    /// <summary>piezas: [{tipo: pilar|viga|riostra, inicio:[x,y,z], fin:[x,y,z], perfil, material, clase, nombre, posicion{}, uda{}}]</summary>
    public static JToken crear_piezas(JObject a)
    {
        var m = Modelo();
        var lista = a["piezas"] as JArray ?? throw new ErrorPuente("Falta «piezas» (lista).");
        var creadas = new JArray(); var errores = new JArray();
        int i = 0;
        foreach (JObject o in lista)
        {
            var tipo = ((string)o["tipo"] ?? "viga").ToLowerInvariant();
            try
            {
                var zapata = tipo == "zapata";
                var b = new Beam(tipo == "pilar" ? Beam.BeamTypeEnum.COLUMN : zapata ? Beam.BeamTypeEnum.PAD_FOOTING : Beam.BeamTypeEnum.BEAM);
                if (zapata && o["centro"] != null)
                {
                    // Zapata aislada: centro de la cara superior, ancho (X) x largo (Y) x canto, en mm.
                    var c = P(o["centro"]);
                    double canto = (double?)o["canto"] ?? throw new ErrorPuente("zapata: falta «canto»");
                    double ancho = (double?)o["ancho"] ?? throw new ErrorPuente("zapata: falta «ancho»");
                    double largo = (double?)o["largo"] ?? ancho;
                    b.StartPoint = c; b.EndPoint = new Point(c.X, c.Y, c.Z - canto);
                    b.Profile.ProfileString = (string)o["perfil"] ?? $"{largo:0.#}*{ancho:0.#}";
                }
                else
                {
                    b.StartPoint = P(o["inicio"]); b.EndPoint = P(o["fin"]);
                    b.Profile.ProfileString = (string)o["perfil"] ?? throw new ErrorPuente("falta «perfil»");
                }
                b.Material.MaterialString = (string)o["material"] ?? (zapata ? "C25/30" : "S275JR");
                b.Class = (string)o["clase"] ?? (tipo == "pilar" ? "2" : tipo == "viga" ? "3" : zapata ? "8" : "4");
                b.Name = (string)o["nombre"] ?? (tipo == "pilar" ? "PILAR" : tipo == "viga" ? "VIGA" : zapata ? "ZAPATA" : "RIOSTRA");
                if (o["prefijo"] != null) b.AssemblyNumber.Prefix = (string)o["prefijo"];
                Posicion(b, o, zapata ? "pilar" : tipo);
                if (!b.Insert()) throw new ErrorPuente("Tekla rechaza la pieza (¿perfil «" + b.Profile.ProfileString + "» o material «" + b.Material.MaterialString + "» inexistentes?)");
                Udas(b, o["uda"]);
                creadas.Add(new JObject { ["i"] = i, ["id"] = b.Identifier.ID, ["guid"] = b.Identifier.GUID.ToString() });
            }
            catch (Exception e) { errores.Add(new JObject { ["i"] = i, ["error"] = e.Message }); }
            i++;
        }
        m.CommitChanges();
        return new JObject { ["creadas"] = creadas.Count, ["errores"] = errores, ["piezas"] = creadas };
    }

    /// <summary>losas: [{contorno:[[x,y,z],...], espesor, material, clase, nombre, perfil, tipo: losa|chapa, huecos:[[[x,y,z],...]]}]</summary>
    public static JToken crear_losas(JObject a)
    {
        var m = Modelo();
        var lista = a["losas"] as JArray ?? throw new ErrorPuente("Falta «losas» (lista).");
        var creadas = new JArray(); var errores = new JArray();
        int i = 0;
        foreach (JObject o in lista)
        {
            try
            {
                var esLosa = ((string)o["tipo"] ?? "losa").ToLowerInvariant() != "chapa";
                var cp = NuevaPlaca(esLosa);
                foreach (var pt in (o["contorno"] as JArray) ?? throw new ErrorPuente("falta «contorno»")) cp.AddContourPoint(new ContourPoint(P(pt), null));
                if (cp.Contour.ContourPoints.Count < 3) throw new ErrorPuente("el contorno necesita 3 puntos o más");
                double esp = (double?)o["espesor"] ?? 200;
                cp.Profile.ProfileString = (string)o["perfil"] ?? ("PL" + esp.ToString("0.##", Inv));
                cp.Material.MaterialString = (string)o["material"] ?? (esLosa ? "C25/30" : "S275JR");
                cp.Class = (string)o["clase"] ?? (esLosa ? "1" : "5");
                cp.Name = (string)o["nombre"] ?? (esLosa ? "LOSA" : "CHAPA");
                Posicion(cp, o, "losa");
                if (!cp.Insert()) throw new ErrorPuente("Tekla rechaza la losa (¿perfil «" + cp.Profile.ProfileString + "» o material «" + cp.Material.MaterialString + "»?)");
                Udas(cp, o["uda"]);
                int nh = 0;
                if (o["huecos"] is JArray hs) foreach (JArray h in hs) { Hueco(cp, h); nh++; }
                creadas.Add(new JObject { ["i"] = i, ["id"] = cp.Identifier.ID, ["guid"] = cp.Identifier.GUID.ToString(), ["huecos"] = nh });
            }
            catch (Exception e) { errores.Add(new JObject { ["i"] = i, ["error"] = e.Message }); }
            i++;
        }
        m.CommitChanges();
        return new JObject { ["creadas"] = creadas.Count, ["errores"] = errores, ["losas"] = creadas };
    }

    static ContourPlate NuevaPlaca(bool losa)
    {
        var ctor = typeof(ContourPlate).GetConstructor(new[] { typeof(ContourPlate.ContourPlateTypeEnum) });
        if (ctor != null) return (ContourPlate)ctor.Invoke(new object[] { losa ? ContourPlate.ContourPlateTypeEnum.SLAB : ContourPlate.ContourPlateTypeEnum.PLATE });
        return new ContourPlate();
    }

    static void Hueco(Part padre, JArray contorno)
    {
        var corte = new ContourPlate();
        foreach (var pt in contorno) { var p = P(pt); corte.AddContourPoint(new ContourPoint(p, null)); }
        corte.Profile.ProfileString = "PL2000";
        corte.Material.MaterialString = padre.Material.MaterialString;
        corte.Class = BooleanPart.BooleanOperativeClassName;
        corte.Position.Depth = Position.DepthEnum.MIDDLE;
        if (!corte.Insert()) throw new ErrorPuente("no se pudo crear el volumen de corte del hueco");
        var bp = new BooleanPart { Father = padre };
        bp.SetOperativePart(corte);
        var ok = bp.Insert();
        corte.Delete();
        if (!ok) throw new ErrorPuente("Tekla no ha hecho el corte del hueco");
    }

    /// <summary>huecos: [{pieza: id|guid, contorno:[[x,y,z],...]}] — corte pasante perpendicular al contorno.</summary>
    public static JToken crear_huecos(JObject a)
    {
        var m = Modelo();
        var lista = a["huecos"] as JArray ?? throw new ErrorPuente("Falta «huecos» (lista).");
        int n = 0; var errores = new JArray(); int i = 0;
        foreach (JObject o in lista)
        {
            try { Hueco(PorId(m, o["pieza"]) as Part ?? throw new ErrorPuente("no es una pieza"), (JArray)o["contorno"]); n++; }
            catch (Exception e) { errores.Add(new JObject { ["i"] = i, ["error"] = e.Message }); }
            i++;
        }
        m.CommitChanges();
        return new JObject { ["creados"] = n, ["errores"] = errores };
    }

    public static JToken listar_piezas(JObject a)
    {
        var m = Modelo();
        var l = Buscar(m, a);
        int limite = (int?)a["limite"] ?? 200;
        var r = new JObject { ["total"] = l.Count, ["piezas"] = new JArray(l.Take(limite).Select(p => (JToken)Info(p, (bool?)a["con_peso"] != false))) };
        if (l.Count > limite) r["aviso"] = "Se muestran " + limite + " de " + l.Count + "; sube «limite» o filtra.";
        if (a["uda"] is JArray udas)
        {
            var arr = (JArray)r["piezas"]; int k = 0;
            foreach (var p in l.Take(limite))
            {
                var u = new JObject();
                foreach (var n in udas) { string s = ""; double d = 0; int e = 0; var nom = (string)n; if (p.GetUserProperty(nom, ref s)) u[nom] = s; else if (p.GetUserProperty(nom, ref d)) u[nom] = d; else if (p.GetUserProperty(nom, ref e)) u[nom] = e; }
                ((JObject)arr[k++])["uda"] = u;
            }
        }
        return r;
    }

    /// <summary>cambios: [{id, perfil?, material?, clase?, nombre?, inicio?, fin?, uda?}]  o bien filtro + «poner» {perfil, material, clase, nombre}.</summary>
    public static JToken modificar_piezas(JObject a)
    {
        var m = Modelo();
        var hechos = new JArray(); var errores = new JArray();
        Action<Part, JObject> aplicar = (p, c) =>
        {
            var antes = p.Profile.ProfileString;
            if (c["perfil"] != null) p.Profile.ProfileString = (string)c["perfil"];
            if (c["material"] != null) p.Material.MaterialString = (string)c["material"];
            if (c["clase"] != null) p.Class = (string)c["clase"];
            if (c["nombre"] != null) p.Name = (string)c["nombre"];
            if (p is Beam b) { if (c["inicio"] != null) b.StartPoint = P(c["inicio"]); if (c["fin"] != null) b.EndPoint = P(c["fin"]); }
            if (c["posicion"] != null) Posicion(p, c, TipoDe(p));
            if (!p.Modify()) throw new ErrorPuente("Tekla rechaza el cambio (¿perfil «" + p.Profile.ProfileString + "» inexistente?)");
            Udas(p, c["uda"]);
            hechos.Add(new JObject { ["id"] = p.Identifier.ID, ["perfil_antes"] = antes, ["perfil"] = p.Profile.ProfileString });
        };
        if (a["cambios"] is JArray cambios)
            foreach (JObject c in cambios)
            {
                try { aplicar(PorId(m, c["id"]) as Part ?? throw new ErrorPuente("no es una pieza"), c); }
                catch (Exception e) { errores.Add(new JObject { ["id"] = c["id"], ["error"] = e.Message }); }
            }
        else if (a["poner"] is JObject poner)
        {
            if (a["ids"] == null && a["tipo"] == null && a["nombre"] == null && a["perfil"] == null && a["material"] == null && a["clase"] == null && (bool?)a["seleccion"] != true)
                throw new ErrorPuente("Con «poner» hace falta un filtro (ids, tipo, nombre, perfil, material, clase o seleccion).");
            foreach (var p in Buscar(m, a))
            {
                try { aplicar(p, poner); } catch (Exception e) { errores.Add(new JObject { ["id"] = p.Identifier.ID, ["error"] = e.Message }); }
            }
        }
        else throw new ErrorPuente("Hace falta «cambios» (lista) o un filtro con «poner».");
        m.CommitChanges();
        return new JObject { ["modificadas"] = hechos.Count, ["errores"] = errores, ["piezas"] = hechos };
    }

    /// <summary>Borra por ids o filtro. Para borrarlo todo: todo=true.</summary>
    public static JToken borrar(JObject a)
    {
        var m = Modelo();
        int n = 0;
        if (a["ids"] is JArray ids && ids.Count > 0)
        {
            foreach (var t in ids) if (PorId(m, t).Delete()) n++;
        }
        else
        {
            bool hayFiltro = a["tipo"] != null || a["nombre"] != null || a["perfil"] != null || a["material"] != null || a["clase"] != null || (bool?)a["seleccion"] == true;
            if (!hayFiltro && (bool?)a["todo"] != true) throw new ErrorPuente("Sin ids ni filtro no borro nada: pasa todo=true si de verdad quieres vaciar el modelo.");
            if (!hayFiltro)
            {
                var en = m.GetModelObjectSelector().GetAllObjectsWithType(new[] { typeof(BaseComponent) });
                var comps = new List<ModelObject>(); while (en.MoveNext()) comps.Add(en.Current);
                foreach (var c in comps) c.Delete();
            }
            foreach (var p in Buscar(m, a)) if (p.Delete()) n++;
        }
        m.CommitChanges();
        return new JObject { ["borrados"] = n };
    }

    public static JToken pesos(JObject a)
    {
        var m = Modelo();
        var l = Buscar(m, a);
        var por = ((string)a["agrupar"] ?? "perfil").ToLowerInvariant();
        var grupos = new SortedDictionary<string, double[]>();
        double total = 0;
        foreach (var p in l)
        {
            double w = 0, len = 0; p.GetReportProperty("WEIGHT", ref w); p.GetReportProperty("LENGTH", ref len);
            var k = por == "material" ? p.Material.MaterialString : por == "clase" ? p.Class : por == "nombre" ? p.Name : por == "tipo" ? TipoDe(p) : p.Profile.ProfileString;
            if (!grupos.TryGetValue(k, out var g)) grupos[k] = g = new double[3];
            g[0] += 1; g[1] += w; g[2] += len; total += w;
        }
        return new JObject
        {
            ["piezas"] = l.Count, ["peso_total_kg"] = Math.Round(total, 1), ["agrupado_por"] = por,
            ["grupos"] = new JArray(grupos.Select(kv => (JToken)new JObject { ["grupo"] = kv.Key, ["piezas"] = (int)kv.Value[0], ["peso_kg"] = Math.Round(kv.Value[1], 1), ["longitud_m"] = Math.Round(kv.Value[2] / 1000.0, 2) })),
        };
    }

    // ------------------------------------------------------------------ catálogos
    public static JToken perfiles(JObject a)
    {
        Modelo();
        var buscar = ((string)a["buscar"] ?? "").ToUpperInvariant().Replace(" ", "");
        int limite = (int?)a["limite"] ?? 100;
        var en = new CatalogHandler().GetLibraryProfileItems();
        var nombres = new List<string>(); var familias = new SortedDictionary<string, int>();
        while (en.MoveNext())
        {
            if (!(en.Current is LibraryProfileItem li)) continue;
            var n = li.ProfileName;
            var fam = new string(n.TakeWhile(c => !char.IsDigit(c)).ToArray());
            familias[fam] = familias.TryGetValue(fam, out var c0) ? c0 + 1 : 1;
            if (buscar.Length == 0 || n.ToUpperInvariant().Contains(buscar)) nombres.Add(n);
        }
        if (buscar.Length == 0 && (bool?)a["todos"] != true) return new JObject { ["familias"] = new JObject(familias.Select(kv => new JProperty(kv.Key, kv.Value))), ["nota"] = "Pasa «buscar» (p. ej. HEA2 o IPE) para ver nombres." };
        if ((bool?)a["todos"] == true) limite = int.MaxValue;
        return new JObject { ["total"] = nombres.Count, ["perfiles"] = new JArray(nombres.Take(limite)) };
    }

    public static JToken materiales(JObject a)
    {
        Modelo();
        var buscar = ((string)a["buscar"] ?? "").ToUpperInvariant();
        var en = new CatalogHandler().GetMaterialItems();
        var l = new List<string>();
        while (en.MoveNext()) if (buscar.Length == 0 || en.Current.MaterialName.ToUpperInvariant().Contains(buscar)) l.Add(en.Current.MaterialName);
        return new JArray(l);
    }

    // ------------------------------------------------------------------ uniones (componentes)
    /// <summary>numero: nº del componente de Tekla (144 chapa de testa, 1004 placa base, 141 cartela...). secundarias vacías = detalle.</summary>
    public static JToken crear_union(JObject a)
    {
        var m = Modelo();
        var prim = PorId(m, a["primaria"] ?? throw new ErrorPuente("Falta «primaria».")) as Part ?? throw new ErrorPuente("La primaria no es una pieza.");
        int numero = (int?)a["numero"] ?? throw new ErrorPuente("Falta «numero» (nº de componente de Tekla).");
        var secs = (a["secundarias"] as JArray ?? new JArray()).Select(t => PorId(m, t)).ToList();
        var attrs = (string)a["atributos"] ?? "standard";
        BaseComponent comp;
        bool ok;
        if (secs.Count == 0)
        {
            var d = new Detail { Name = (string)a["nombre"] ?? "", Number = numero };
            d.LoadAttributesFromFile(attrs);
            d.UpVector = new Vector(0, 0, 0);
            d.PositionType = Tekla.Structures.PositionTypeEnum.MIDDLE_PLANE;
            d.AutoDirectionType = Tekla.Structures.AutoDirectionTypeEnum.AUTODIR_DETAIL;
            d.DetailType = Tekla.Structures.DetailTypeEnum.END;
            d.SetPrimaryObject(prim);
            Point rp;
            if (a["punto"] != null) rp = P(a["punto"]);
            else if (prim is Beam pb) rp = pb.StartPoint.Z <= pb.EndPoint.Z ? pb.StartPoint : pb.EndPoint;
            else throw new ErrorPuente("Para un detalle hace falta «punto».");
            d.SetReferencePoint(rp);
            Parametros(d, a["parametros"]);
            ok = d.Insert(); comp = d;
        }
        else
        {
            var c = new Connection { Name = (string)a["nombre"] ?? "", Number = numero };
            c.LoadAttributesFromFile(attrs);
            c.UpVector = new Vector(0, 0, 1000);
            c.PositionType = Tekla.Structures.PositionTypeEnum.COLLISION_PLANE;
            c.SetPrimaryObject(prim);
            if (secs.Count == 1) c.SetSecondaryObject(secs[0]); else c.SetSecondaryObjects(new ArrayList(secs));
            Parametros(c, a["parametros"]);
            ok = c.Insert(); comp = c;
        }
        if (!ok) throw new ErrorPuente("Tekla no ha insertado el componente " + numero + " (¿número incorrecto, piezas mal elegidas o licencia sin detallado?).");
        m.CommitChanges();
        return new JObject { ["id"] = comp.Identifier.ID, ["numero"] = numero };
    }

    static void Parametros(BaseComponent c, JToken t)
    {
        if (!(t is JObject o)) return;
        foreach (var kv in o)
        {
            if (kv.Value.Type == JTokenType.Integer) c.SetAttribute(kv.Key, (int)kv.Value);
            else if (kv.Value.Type == JTokenType.Float) c.SetAttribute(kv.Key, (double)kv.Value);
            else c.SetAttribute(kv.Key, (string)kv.Value);
        }
    }

    public static JToken listar_componentes(JObject a)
    {
        var m = Modelo();
        var r = new JArray();
        var en = m.GetModelObjectSelector().GetAllObjectsWithType(new[] { typeof(BaseComponent) });
        while (en.MoveNext())
        {
            if (!(en.Current is BaseComponent c)) continue;
            var o = new JObject { ["id"] = c.Identifier.ID, ["clase"] = c.GetType().Name, ["nombre"] = c.Name, ["numero"] = c.Number };
            if (c is Connection cn) { o["primaria"] = cn.GetPrimaryObject()?.Identifier.ID; o["secundarias"] = new JArray(cn.GetSecondaryObjects().Cast<ModelObject>().Select(x => x.Identifier.ID)); }
            r.Add(o);
        }
        return r;
    }

    // ------------------------------------------------------------------ salidas
    public static JToken exportar_ifc(JObject a)
    {
        var m = Modelo();
        var ruta = (string)a["ruta"];
        if (string.IsNullOrWhiteSpace(ruta)) ruta = Path.Combine(m.GetInfo().ModelPath, "IFC", Path.GetFileNameWithoutExtension(m.GetInfo().ModelName) + ".ifc");
        Directory.CreateDirectory(Path.GetDirectoryName(ruta));
        var version = ((string)a["version"] ?? "ifc4").ToLowerInvariant().Replace(".", "").Replace("x", "X");
        var ver = version.StartsWith("ifc2") ? Operation.IFCExportVersionEnum.IFC2x3 : version == "ifc43" ? Operation.IFCExportVersionEnum.IFC43 : Operation.IFCExportVersionEnum.IFC4;
        var flags = new Operation.IFCExportFlags { IsAssembliesEnabled = true, IsBoltsEnabled = true, IsWeldsEnabled = true, IsGridsEnabled = true, IsRebarsEnabled = true };
        bool ok = Operation.CreateIFC4ExportFromAll(ruta, Enumerado(a["vista"], Operation.IFCExportViewTypeEnum.REFERENCE_VIEW), ver, new List<string>(), new List<string>(),
            Operation.ExportBasePoint.GLOBAL, "NAME", "CLASS", flags, "");
        var existe = File.Exists(ruta);
        if (!ok && !existe) throw new ErrorPuente("Tekla no ha exportado el IFC.");
        return new JObject { ["ruta"] = ruta, ["bytes"] = existe ? new FileInfo(ruta).Length : 0, ["version"] = ver.ToString() };
    }

    /// <summary>Carpetas donde Tekla busca plantillas con el entorno y rol activos (no recursivo): modelo, proyecto, empresa, sistema.</summary>
    static List<string> RutasPlantillas(Model m)
    {
        var l = new List<string> { m.GetInfo().ModelPath };
        foreach (var k in new[] { "XS_PROJECT", "XS_FIRM", "XS_SYSTEM", "XS_TEMPLATE_DIRECTORY", "XS_TEMPLATE_DIRECTORY_SYSTEM" })
        {
            string s = "";
            Tekla.Structures.TeklaStructuresSettings.GetAdvancedOption(k, ref s);
            if (!string.IsNullOrEmpty(s)) l.AddRange(s.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0));
        }
        return l.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    static string RaizEntornos()
    {
        string s = "";
        Tekla.Structures.TeklaStructuresSettings.GetAdvancedOption("XS_TEMPLATE_DIRECTORY_SYSTEM", ref s);
        int i = (s ?? "").IndexOf("\\environments\\", StringComparison.OrdinalIgnoreCase);
        var r = i > 0 ? s.Substring(0, i + "\\environments".Length) : null;
        return r != null && Directory.Exists(r) ? r : null;
    }

    static IEnumerable<string> Rpt(string dir, SearchOption op)
    {
        try { return Directory.EnumerateFiles(dir, "*.rpt", op).Where(f => !Path.GetFileName(f).Contains("---")).ToList(); }
        catch { return new string[0]; }
    }

    public static JToken plantillas_informe(JObject a)
    {
        var m = Modelo();
        var b = ((string)a["buscar"] ?? "").ToLowerInvariant();
        var activas = RutasPlantillas(m).SelectMany(d => Rpt(d, SearchOption.TopDirectoryOnly)).Select(Path.GetFileNameWithoutExtension)
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(n => n.ToLowerInvariant().Contains(b)).OrderBy(n => n).ToList();
        var raiz = RaizEntornos();
        var otras = raiz == null ? new List<string>() : Rpt(raiz, SearchOption.AllDirectories).Select(Path.GetFileNameWithoutExtension)
            .Distinct(StringComparer.OrdinalIgnoreCase).Where(n => n.ToLowerInvariant().Contains(b) && !activas.Contains(n, StringComparer.OrdinalIgnoreCase)).OrderBy(n => n).ToList();
        return new JObject
        {
            ["activas"] = new JArray(activas.Take(200)),
            ["otros_entornos"] = new JArray(otras.Take(200)),
            ["nota"] = "Las de otros entornos o roles también valen: ts_informe copia la plantilla un momento a la carpeta del modelo.",
        };
    }

    public static JToken informe(JObject a)
    {
        var m = Modelo();
        var plantilla = (string)a["plantilla"] ?? throw new ErrorPuente("Falta «plantilla» (nombre de la plantilla de informe, p. ej. Material_List).");
        var carpeta = m.GetInfo().ModelPath;
        var ruta = (string)a["ruta"] ?? Path.Combine(carpeta, "Reports", plantilla + ".xsr");
        Directory.CreateDirectory(Path.GetDirectoryName(ruta));
        // Tekla solo encuentra plantillas en las carpetas del entorno y rol activos (p. ej. con el rol Engineering no
        // ve las de Steel\Detailing) y entonces CreateReportFromAll devuelve false. Si está en otro entorno, se copia
        // a la carpeta del modelo mientras se genera.
        string copia = null;
        if (!RutasPlantillas(m).Any(d => File.Exists(Path.Combine(d, plantilla + ".rpt"))))
        {
            var raiz = RaizEntornos();
            var origen = raiz == null ? null : Rpt(raiz, SearchOption.AllDirectories).FirstOrDefault(f => string.Equals(Path.GetFileNameWithoutExtension(f), plantilla, StringComparison.OrdinalIgnoreCase));
            if (origen == null) throw new ErrorPuente("No existe la plantilla «" + plantilla + "» en ningún entorno (mira ts_plantillas_informe).");
            copia = Path.Combine(carpeta, plantilla + ".rpt");
            File.Copy(origen, copia);
        }
        bool ok;
        try { ok = Operation.CreateReportFromAll(plantilla, ruta, (string)a["titulo1"] ?? "", (string)a["titulo2"] ?? "", (string)a["titulo3"] ?? ""); }
        finally { if (copia != null) try { File.Delete(copia); } catch { } }
        if (!ok || !File.Exists(ruta)) throw new ErrorPuente("Tekla no ha generado el informe «" + plantilla + "».");
        var texto = File.ReadAllText(ruta);
        var r = new JObject { ["ruta"] = ruta, ["texto"] = texto.Length > 6000 ? texto.Substring(0, 6000) + "\n[...]" : texto };
        if (copia != null) r["nota"] = "Plantilla de otro entorno o rol: copiada a la carpeta del modelo solo mientras se generaba.";
        return r;
    }

    // ------------------------------------------------------------------ vista
    public static JToken vista(JObject a)
    {
        var m = Modelo();
        var piezas = (a["ids"] != null || a["tipo"] != null || a["nombre"] != null || a["perfil"] != null || a["clase"] != null) ? Buscar(m, a) : Todas(m);
        if ((bool?)a["seleccionar"] == true) new TSMUI.ModelObjectSelector().Select(new ArrayList(piezas));
        int n = 0;
        if (piezas.Count > 0)
        {
            Point min = null, max = null;
            foreach (var p in piezas)
            {
                var s = p.GetSolid(); if (s == null) continue;
                if (min == null) { min = new Point(s.MinimumPoint); max = new Point(s.MaximumPoint); continue; }
                min.X = Math.Min(min.X, s.MinimumPoint.X); min.Y = Math.Min(min.Y, s.MinimumPoint.Y); min.Z = Math.Min(min.Z, s.MinimumPoint.Z);
                max.X = Math.Max(max.X, s.MaximumPoint.X); max.Y = Math.Max(max.Y, s.MaximumPoint.Y); max.Z = Math.Max(max.Z, s.MaximumPoint.Z);
            }
            if (min != null)
            {
                var caja = new AABB(min, max);
                var vs = TSMUI.ViewHandler.GetVisibleViews();
                while (vs.MoveNext()) { TSMUI.ViewHandler.ZoomToBoundingBox(vs.Current, caja); TSMUI.ViewHandler.RedrawView(vs.Current); n++; }
            }
        }
        return new JObject { ["vistas"] = n, ["piezas"] = piezas.Count };
    }
}
