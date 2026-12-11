// Losas de TSD como solo diafragma: para losas que se calculan fuera de TSD (nervadas), cuyas cargas entran como
// cargas lineales sobre las vigas. Se borran las cargas de área de las losas y se deja el espesor en 1 mm (sin peso).
using System.Text.Json.Nodes;
using TSD.API.Remoting.Loading;

public static partial class Comandos
{
    /// <summary>espesor (mm, 1 por defecto); casos: nombres o parte del nombre de los casos cuyas cargas de losa se
    /// borran (por defecto todos los de muerta, viva y viva de techo). Devuelve lo borrado y los espesores.</summary>
    public static async Task<JsonNode> losas_diafragma(Ctx c, JsonObject a)
    {
        var m = c.M;
        double espesor = (double?)a["espesor"] ?? 1.0;
        var filtro = (a["casos"] as JsonArray)?.Select(x => (string)x).ToList();
        var borradas = new JsonObject();
        foreach (var lc in await m.GetLoadcasesAsync(null, c.ct))
        {
            var tipo = lc.Type.Value;
            bool toca = filtro != null ? filtro.Any(f => lc.Name.Contains(f))
                : tipo == LoadcaseType.Dead || tipo == LoadcaseType.Imposed || tipo == LoadcaseType.RoofImposed;
            if (!toca) continue;
            var losas = (await lc.GetLoadsAsync(new[] { LoadType.Slab }, c.ct)).ToList();
            if (losas.Count == 0) continue;
            await m.RemoveEntityAsync(losas, c.ct);
            borradas[lc.Name] = losas.Count;
        }
        int n = 0;
        foreach (var s in await m.GetSlabsAsync(null, c.ct))
        {
            var d = s.SlabData.Value;
            if (d.Depth.IsApplicable && Math.Abs(d.Depth.Value - espesor) > 1e-6) { d.Depth.Value = espesor; await s.UpdateAsync(c.ct); n++; }
        }
        return new JsonObject { ["cargas_borradas"] = borradas, ["losas_cambiadas"] = n, ["espesor"] = espesor };
    }
}
