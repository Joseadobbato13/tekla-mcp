// Armado de hormigón calculado por TSD y comprobaciones que lo gobiernan (memoria de cálculo).
using System.Text.Json.Nodes;
using TSD.API.Remoting.Common;
using TSD.API.Remoting.Common.Properties;
using TSD.API.Remoting.Materials;
using TSD.API.Remoting.Reinforcement;
using TSD.API.Remoting.Report;
using TSD.API.Remoting.Structure;

public static partial class Comandos
{
    static T V<T>(IReadOnlyProperty<T> p)
    {
        try { return p != null && p.IsApplicable ? p.Value : default; } catch { return default; }
    }

    static JsonObject Barras(IReinforcementBarDetailingGroup g)
    {
        var sz = V(g.Size);
        var o = new JsonObject { ["n"] = g.Count, ["diametro"] = sz != null ? R(sz.Diameter, 1) : null };
        if (sz != null) o["area_mm2"] = R(g.Count * sz.Area, 1);
        if (sz?.Grade != null) o["grado"] = sz.Grade.Name;
        return o;
    }

    /// <summary>Armado longitudinal y transversal de un miembro de hormigón.</summary>
    static JsonObject ArmadoMiembro(IReinforcementCollection rc)
    {
        var lon = new JsonArray();
        var est = new JsonArray();
        if (rc.LongitudinalBarSchedulingGroups.Count > 0)
            foreach (var gp in rc.LongitudinalBarSchedulingGroups)
            {
                var g = gp.Value; if (g == null || g.Count == 0) continue;
                var o = Barras(g);
                o["cara"] = V(g.Zone) switch { BeamReinforcementZoneType.Top => "superior", BeamReinforcementZoneType.Bottom => "inferior", _ => "?" };
                o["posicion"] = V(g.Position) switch { BeamReinforcementGroupPosition.Left => "apoyo inicio", BeamReinforcementGroupPosition.Right => "apoyo fin", BeamReinforcementGroupPosition.Centre => "vano", _ => "?" };
                o["vano"] = V(g.EdgeIndex);
                if (V(g.IsSideFaceBarGroup)) o["lateral"] = true;
                lon.Add(o);
            }
        else
            foreach (var gp in rc.LongitudinalBarGroups)
            {
                var g = gp.Value; if (g == null || g.Count == 0) continue;
                var o = Barras(g);
                if (V(g.IsSideFaceBarGroup)) o["lateral"] = true;
                lon.Add(o);
            }
        if (rc.LinkSchedulingGroups.Count > 0)
            foreach (var gp in rc.LinkSchedulingGroups)
            {
                var g = gp.Value; if (g == null || g.Count == 0) continue;
                var sz = V(g.Size);
                est.Add(new JsonObject
                {
                    ["diametro"] = sz != null ? R(sz.Diameter, 1) : null, ["separacion"] = R(V(g.CentreSpacing), 0), ["ramas"] = V(g.LegCount),
                    ["cantidad"] = g.Count, ["vano"] = V(g.EdgeIndex), ["torsion"] = V(g.HasTorsionLinks) ? true : null,
                });
            }
        else
            foreach (var gp in rc.LinkGroups)
            {
                var g = gp.Value; if (g == null || g.Count == 0) continue;
                var sz = V(g.Size);
                est.Add(new JsonObject { ["diametro"] = sz != null ? R(sz.Diameter, 1) : null, ["separacion"] = R(V(g.CentreSpacing), 0), ["cantidad"] = g.Count });
            }
        return new JsonObject { ["longitudinal"] = lon, ["estribos"] = est };
    }

    static string Texto(IReportTableLineItem it) => it switch
    {
        IReportTableLineItemCombined c => c.Text,
        IReportTableLineItemText t => t.Text,
        _ => null,
    };

    static double? Numero(IReportTableLineItem it) => it switch
    {
        IReportTableLineItemCombined c => c.Value,
        IReportTableLineItemDoubleValue d => d.Value,
        _ => null,
    };

    static bool EsComprobacion(string desc)
    {
        var d = desc.ToLowerInvariant();
        // Eurocódigo: «... utilization ratio» / «... resistance ratio». ACI/AISC y otras normas suelen decir
        // «unity check», «capacity ratio», «interaction ratio» o «demand/capacity»: se aceptan también.
        return d.Contains("utilization ratio") || d.Contains("utilisation ratio") || d.Contains("resistance ratio")
            || d.Contains("unity") || d.Contains("capacity ratio") || d.Contains("interaction ratio") || d.Contains("demand/capacity")
            || d.Contains("d/c ratio") || d.Contains("stress ratio");
    }

    /// <summary>Recorre la memoria de cálculo y saca cada «ratio» de comprobación con el sitio donde se da.</summary>
    static void Comprobaciones(ICalculationsNode n, List<string> ruta, bool grillage, List<(string desc, string donde, double ratio)> sal)
    {
        if (!grillage && n.Name != null && n.Name.Contains("Grillage")) return;
        ruta.Add(n.Name);
        double? ld = null, ldmax = null;
        foreach (var it in n.Items)
        {
            if (it is not IReportTable t) continue;
            foreach (var l in t.Lines)
            {
                if (l.Items.Count == 0) continue;
                var desc = Texto(l.Items[0]);
                if (string.IsNullOrEmpty(desc)) continue;
                double? val = null;
                for (int i = l.Items.Count - 1; i >= 1 && val == null; i--) val = Numero(l.Items[i]);
                if (val == null) continue;
                if (EsComprobacion(desc)) sal.Add((desc, string.Join(" / ", ruta.Skip(1).Where(x => !string.IsNullOrEmpty(x))), val.Value));
                else if (desc.StartsWith("Actual span/effective depth ratio")) ld = val;
                else if (desc.StartsWith("Maximum allowable span/effective depth ratio")) ldmax = val;
            }
        }
        if (ld != null && ldmax > 0) sal.Add(("Deflection (span/depth) ratio", string.Join(" / ", ruta.Skip(1).Where(x => !string.IsNullOrEmpty(x))), ld.Value / ldmax.Value));
        foreach (var c in n.Nodes) Comprobaciones(c, ruta, grillage, sal);
        ruta.RemoveAt(ruta.Count - 1);
    }

    /// <summary>indices?: [..], nombres?: [..], comprobaciones (true), max_comprobaciones (6), grillage (false).
    /// Sin indices ni nombres: todos los miembros de hormigón.</summary>
    public static async Task<JsonNode> armado(Ctx c, JsonObject a)
    {
        IEnumerable<int> indices = (a["indices"] as JsonArray)?.Select(x => (int)x).ToList();
        var nombres = (a["nombres"] as JsonArray)?.Select(x => Clave((string)x)).ToHashSet();
        bool conComp = (bool?)a["comprobaciones"] ?? true, grillage = (bool?)a["grillage"] ?? false;
        int maxComp = (int?)a["max_comprobaciones"] ?? 6;
        var pts = await Puntos(c);
        var mem = (await c.M.GetMembersAsync(indices, c.ct)).Where(x => x.Data.Value.MaterialType.Value == MaterialType.Concrete).ToList();
        if (nombres != null) mem = mem.Where(x => nombres.Contains(Clave(x.Name))).ToList();
        var arr = new JsonArray();
        foreach (var x in mem)
        {
            var info = await InfoMiembro(c, x, pts);
            var o = new JsonObject
            {
                ["indice"] = x.Index, ["nombre"] = x.Name, ["tipo"] = (string)info["tipo"], ["seccion"] = (string)info["seccion"],
                ["estado"] = info["estado"]?.DeepClone(), ["ratio"] = info["ratio"]?.DeepClone(),
            };
            var rc = await x.GetReinforcementAsync(c.ct);
            if (rc == null) o["aviso"] = "sin armado: ¿se ha calculado el hormigón (tsd_calcular diseno=hormigon)?";
            else foreach (var kv in ArmadoMiembro(rc)) o[kv.Key] = kv.Value?.DeepClone();
            if (conComp)
            {
                var sal = new List<(string desc, string donde, double ratio)>();
                try
                {
                    var raiz = await x.GetCalculationsAsync(CheckResultType.Static, false, c.ct);
                    if (raiz != null) Comprobaciones(raiz, new List<string>(), grillage, sal);
                }
                catch (Exception e) { o["aviso_comprobaciones"] = e.GetType().Name + ": " + e.Message.Split('\n')[0]; }
                var orden = sal.OrderByDescending(s => s.ratio).ToList();
                if (orden.Count == 0 && o["aviso_comprobaciones"] == null)
                    o["aviso_comprobaciones"] = "la memoria de cálculo no tiene ninguna línea de aprovechamiento reconocible (filtro hecho con " +
                        "los textos del Eurocódigo): con otra norma, revisar EsComprobacion en ComandosArmado.cs";
                if (orden.Count > 0) o["gobierna"] = new JsonObject { ["comprobacion"] = orden[0].desc, ["donde"] = orden[0].donde, ["ratio"] = R(orden[0].ratio) };
                o["comprobaciones"] = new JsonArray(orden.Take(maxComp).Select(s => (JsonNode)new JsonObject { ["comprobacion"] = s.desc, ["donde"] = s.donde, ["ratio"] = R(s.ratio) }).ToArray());
            }
            arr.Add(o);
        }
        return new JsonObject { ["miembros"] = arr.Count, ["armado"] = arr };
    }
}
