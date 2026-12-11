// Zapatas aisladas en TSD: crearlas bajo los pilares de base y leer su tamaño, armado y comprobación.
// La API crea y lee, pero NO tiene orden para dimensionarlas: RunDesignAsync no incluye la cimentación.
// Hay que pulsar «Design Foundations» en TSD entre crear y leer.
using System.Text.Json.Nodes;
using TSD.API.Remoting.Common;
using TSD.API.Remoting.Common.Properties;
using TSD.API.Remoting.Foundations;
using TSD.API.Remoting.Foundations.Create;
using TSD.API.Remoting.Geometry;
using TSD.API.Remoting.Materials;
using TSD.API.Remoting.Reinforcement;
using TSD.API.Remoting.Structure;

public static partial class Comandos
{
    static double? Mm(IReadOnlyProperty<double> p) { var v = V(p); return p != null && p.IsApplicable ? R(v, 1) : null; }

    static JsonObject CapaZapata(ISlabReinforcement t)
    {
        if (t == null) return null;
        var o = new JsonObject();
        // Malla electrosoldada (TSD la elige en zapatas si la configuración lo permite): una sola «capa» con las dos
        // direcciones; SizeOutside es IReinforcementMeshSize y no IReinforcementBarSize.
        if (V(t.SizeOutside) is IReinforcementMeshSize ms)
        {
            JsonObject Dir(ReinforcementBarDirection d) => new JsonObject
            {
                ["diametro"] = R(ms.GetDiameter(d), 1), ["separacion"] = R(ms.GetSpacing(d), 1), ["as_mm2_m"] = R(ms.GetAreaPerLength(d) * 1000, 1),
            };
            o["malla"] = new JsonObject
            {
                ["nombre"] = ms.Size, ["longitudinal"] = Dir(ReinforcementBarDirection.Longitudinal),
                ["transversal"] = Dir(ReinforcementBarDirection.Transverse),
            };
            return o;
        }
        var enX = V(t.HasOutsideLayerInXDirection);
        void Capa(string nombre, IReadOnlyProperty<IReinforcementSize> tam, IReadOnlyProperty<double> sep, string dir)
        {
            var sz = V(tam) as IReinforcementBarSize; var s = V(sep);
            if (sz == null || s <= 0) return;
            o[nombre] = new JsonObject { ["diametro"] = R(sz.Diameter, 1), ["separacion"] = R(s, 1), ["direccion"] = dir, ["as_mm2_m"] = R(sz.Area * 1000 / s, 1) };
        }
        Capa("exterior", t.SizeOutside, t.BarDistanceOutside, enX ? "X" : "Y");
        Capa("interior", t.SizeInside, t.BarDistanceInside, enX ? "Y" : "X");
        return o.Count > 0 ? o : null;
    }

    static async Task<JsonObject> InfoZapata(IIsolatedFoundation p, Ctx c)
    {
        var d = p.IsolatedFoundationData.Value;
        var o = new JsonObject
        {
            ["indice"] = p.Index, ["nombre"] = p.Name, ["pilar"] = V(p.SupportedEntityInfo).Index,
            ["forma"] = d.IsolatedFoundationShape.IsApplicable ? d.IsolatedFoundationShape.Value.ToString()
                : (Mm(d.LengthDir1) is double a1 && Mm(d.LengthDir2) is double a2 && Math.Abs(a1 - a2) > 0.5 ? "Rectangular" : "Square"),
            // En zapata cuadrada TSD solo usa LengthDir2.
            ["ancho_dir1"] = Mm(d.LengthDir1) ?? Mm(d.LengthDir2), ["largo_dir2"] = Mm(d.LengthDir2), ["canto"] = Mm(d.Depth),
            ["hormigon"] = d.Concrete.IsApplicable ? d.Concrete.Value?.Name : null,
            ["autodiseno"] = V(d.AutoDesignSize),
        };
        if (d is IPadBaseData pb && pb.AllowableBearingCapacity1.IsApplicable) o["q_adm_kpa"] = R(pb.AllowableBearingCapacity1.Value * 1000, 1);
        string estado = null; double ratio = 0;
        foreach (var kv in p.CheckResults.Value)
        {
            var cr = kv.Value.Value; var st = V(cr.CheckStatus);
            if (st == CheckStatus.Unknown || st == CheckStatus.NotRequired || st == CheckStatus.NotApplicable) continue;
            if (estado == null || V(cr.UtilizationRatio) > ratio) { estado = st.ToString(); ratio = V(cr.UtilizationRatio); }
        }
        o["estado"] = estado ?? "sin dimensionar";
        if (estado != null) o["ratio"] = R(ratio);
        o["armado_inferior"] = CapaZapata(await p.GetBottomReinforcementAsync(c.ct));
        o["armado_superior"] = CapaZapata(await p.GetTopReinforcementAsync(c.ct));
        return o;
    }

    /// <summary>crear?: {pilares?: [índices], ancho?, largo?, canto? (mm), autodiseno?: true, material?, q_adm? (kPa),
    /// relleno? (mm de tierra sobre la zapata = Df - canto; cuenta en el vuelco y en la presión)}.
    /// Sin pilares: todos los que nacen en un apoyo y aún no tienen zapata. Devuelve todas las zapatas.</summary>
    public static async Task<JsonNode> zapatas(Ctx c, JsonObject a)
    {
        var m = c.M; var o = new JsonObject();
        if (a["crear"] is JsonObject cr)
        {
            var existentes = (await m.GetPadBasesAsync(null, c.ct)).Select(p => V(p.SupportedEntityInfo).Index).ToHashSet();
            var mems = (await m.GetMembersAsync((cr["pilares"] as JsonArray)?.Select(x => (int)x).ToList(), c.ct)).ToList();
            var pts = await Puntos(c);
            var apoyos = (await m.GetSupportsAsync(null, c.ct)).Select(s => { var v = s.Coordinates.Value; return ClaveP(new Point3D(v.X, v.Y, v.Z)); }).ToHashSet();
            var pilares = mems.Where(x => x.Data.Value.MemberType.Value.ToString().Contains("Column") && !existentes.Contains(x.Index)).Where(x =>
            {
                var cps = x.MemberNodes.Value.Select(n => pts.TryGetValue(n.Value.ConstructionPointIndex.Value, out var cp) ? cp.Coordinates.Value : (Point3D?)null).Where(q => q != null).Select(q => q.Value).ToList();
                return cps.Count > 0 && apoyos.Contains(ClaveP(cps.OrderBy(q => q.Z).First()));
            }).ToList();
            if (pilares.Count == 0) throw new ErrorPuente("No hay pilares de base sin zapata (un pilar de base es el que nace en un apoyo).");

            var js = await m.CreatePadBaseAttributeSetAsync(c.ct);
            var d = js.IsolatedFoundationData.Value;
            bool auto = (bool?)cr["autodiseno"] ?? true;
            // TSD rechaza asignar una propiedad que no está activa en ese momento, aunque sea al mismo valor.
            static void Poner<T>(IProperty<T> p, T v) { if (p.IsApplicable && !EqualityComparer<T>.Default.Equals(p.Value, v)) p.Value = v; }
            Poner(d.AutoDesignSize, auto); Poner(d.AutoDesignDepth, auto); Poner(d.AutoDesignReinforcement, true);
            double? an = (double?)cr["ancho"], la = (double?)cr["largo"], ca = (double?)cr["canto"];
            double l1 = an ?? la ?? 0, l2 = la ?? an ?? 0;
            bool rect = Math.Abs(l1 - l2) > 0.5;
            // Cuadrada en el juego de atributos (ahí no deja cambiar la forma); la rectangular se ajusta en cada zapata creada.
            if (l2 > 0) Poner(d.LengthDir2, l2);
            if (ca != null) Poner(d.Depth, ca.Value);
            if (cr["material"] != null)
            {
                var nom = (string)cr["material"];
                var lista = (await m.MaterialFactory.GetMaterialsAsync(await Norma(c), MaterialType.Concrete, c.ct)).OfType<IConcrete>();
                d.Concrete.Value = lista.FirstOrDefault(x => Clave(x.Name) == Clave(nom)) ?? throw new ErrorPuente("material «" + nom + "» no está en TSD (mira tsd_materiales)");
            }
            if (cr["q_adm"] != null && d is IPadBaseData pb)
            {
                var q = (double)cr["q_adm"] / 1000; // kPa -> N/mm2
                Poner(pb.AllowableBearingCapacity1, q); Poner(pb.AllowableBearingCapacity2, q);
            }
            if (cr["relleno"] != null) Poner(d.SurchargeDepth, (double)cr["relleno"]);
            if (cr["deslizamiento_impedido"] != null && d is IPadBaseData pd)
            {
                Poner(pd.SlidingInDir1Prevented, (bool)cr["deslizamiento_impedido"]); Poner(pd.SlidingInDir2Prevented, (bool)cr["deslizamiento_impedido"]);
            }
            await js.UpdateAsync(c.ct);
            var pars = pilares.Select(x => (EntityParams)IsolatedFoundationParams.Create(x, js)).ToList();
            var nuevas = (await m.CreateEntityAsync(pars, c.ct)).OfType<IIsolatedFoundation>().ToList();
            if (rect)
                foreach (var p in nuevas)
                {
                    var dp = p.IsolatedFoundationData.Value;
                    Poner(dp.IsolatedFoundationShape, IsolatedFoundationShape.Rectangular);
                    Poner(dp.LengthDir1, l1); Poner(dp.LengthDir2, l2);
                    await p.UpdateAsync(c.ct);
                }
            o["creadas"] = nuevas.Count;
            o["nota"] = "La API no dimensiona zapatas: en TSD pestaña CIMENTACIONES -> «Diseñar bases de zapata» (Foundations -> Design Pad Bases) y vuelve a leerlas con tsd_zapatas.";
        }
        var arr = new JsonArray();
        foreach (var p in await m.GetPadBasesAsync(null, c.ct)) arr.Add(await InfoZapata(p, c));
        o["zapatas"] = arr;
        return o;
    }
}
