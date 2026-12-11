// Armado de hormigón en Tekla Structures: inserta grupos de barras ya decididos (la lógica de detalle está en Python,
// src/tekla_mcp/armado.py). Un grupo = una forma (polilínea de la primera barra) y, si hay más de una barra, el vector
// de reparto hasta la última; Tekla reparte entre las dos con la separación o el número pedidos.
using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;
using Tekla.Structures.Geometry3d;
using Tekla.Structures.Model;

public static partial class Comandos
{
    /// <summary>Prefijo de nombre de las barras que crea tekla-mcp: permite borrarlas y regenerarlas sin tocar las demás.</summary>
    const string PrefijoArmado = "ARM_";

    /// <summary>Gancho estándar del catálogo; con «gancho_largo» en el grupo, gancho propio (CUSTOM_HOOK) con su ángulo,
    /// el radio del grupo y ese largo recto: el estándar solo funciona si el código del catálogo tiene tabla de ganchos.</summary>
    static RebarHookData Gancho(string g, JObject grp = null, double radio = 0.0)
    {
        var h = new RebarHookData();
        var largo = grp?["gancho_largo"];
        if (largo != null && largo.Type != JTokenType.Null && int.TryParse((g ?? "").Trim(), out int ang))
        {
            h.Shape = RebarHookData.RebarHookShapeEnum.CUSTOM_HOOK;
            h.Angle = ang; h.Radius = radio; h.Length = (double)largo;
            return h;
        }
        switch ((g ?? "").Trim())
        {
            case "90": h.Shape = RebarHookData.RebarHookShapeEnum.HOOK_90_DEGREES; break;
            case "135": h.Shape = RebarHookData.RebarHookShapeEnum.HOOK_135_DEGREES; break;
            case "180": h.Shape = RebarHookData.RebarHookShapeEnum.HOOK_180_DEGREES; break;
            default: h.Shape = RebarHookData.RebarHookShapeEnum.NO_HOOK; break;
        }
        return h;
    }

    /// <summary>borrar: true borra antes todas las barras ARM_* (o solo las de «padres» si se dan).
    /// grupos: [{padre: id, nombre, clase, grado, tamano, radio, forma: [[x,y,z]...], reparto?: [dx,dy,dz],
    /// separacion? | numero?, gancho?: "135"|"90"|"" (en los dos extremos), gancho_largo?: mm (gancho propio)}]. Devuelve creados, barras y errores.</summary>
    public static JToken crear_armado(JObject a)
    {
        var m = Modelo();
        int borrados = 0;
        if ((bool?)a["borrar"] == true)
        {
            var padres = (a["padres"] as JArray)?.Select(x => (int)x).ToHashSet();
            var lista = new List<Reinforcement>();
            var e = m.GetModelObjectSelector().GetAllObjects();
            while (e.MoveNext())
                if (e.Current is Reinforcement r && (r.Name ?? "").StartsWith(PrefijoArmado)
                    && (padres == null || (r.Father != null && padres.Contains(r.Father.Identifier.ID))))
                    lista.Add(r);
            foreach (var r in lista) if (r.Delete()) borrados++;
        }

        var grupos = a["grupos"] as JArray ?? new JArray();
        var padresCache = new Dictionary<int, ModelObject>();
        int creados = 0, barras = 0, i = 0;
        var errores = new JArray();
        foreach (JObject g in grupos)
        {
            try
            {
                int pid = (int)g["padre"];
                if (!padresCache.TryGetValue(pid, out var padre))
                    padresCache[pid] = padre = m.SelectModelObject(new Tekla.Structures.Identifier(pid)) ?? throw new ErrorPuente("no existe la pieza " + pid);
                var forma = (g["forma"] as JArray ?? throw new ErrorPuente("falta «forma»")).Select(P).ToList();
                if (forma.Count < 2) throw new ErrorPuente("la forma necesita al menos 2 puntos");
                var nombre = (string)g["nombre"] ?? "BARRA";
                if (!nombre.StartsWith(PrefijoArmado)) nombre = PrefijoArmado + nombre;
                var reparto = g["reparto"] != null && g["reparto"].Type != JTokenType.Null ? P(g["reparto"]) : null;
                bool grupo = reparto != null && (Math.Abs(reparto.X) + Math.Abs(reparto.Y) + Math.Abs(reparto.Z)) > 0.5;
                double radio = (double?)g["radio"] ?? 0.0;

                Reinforcement r;
                if (grupo)
                {
                    var rg = new RebarGroup();
                    var p1 = new Polygon(); foreach (var p in forma) p1.Points.Add(new Point(p));
                    var p2 = new Polygon(); foreach (var p in forma) p2.Points.Add(new Point(p.X + reparto.X, p.Y + reparto.Y, p.Z + reparto.Z));
                    rg.Polygons.Add(p1); rg.Polygons.Add(p2);
                    rg.StartPoint = new Point(forma[0]);
                    rg.EndPoint = new Point(forma[0].X + reparto.X, forma[0].Y + reparto.Y, forma[0].Z + reparto.Z);
                    if (g["numero"] != null)
                    {
                        rg.SpacingType = BaseRebarGroup.RebarGroupSpacingTypeEnum.SPACING_TYPE_EXACT_NUMBER;
                        rg.Spacings.Add((double)(int)g["numero"]);
                    }
                    else
                    {
                        rg.SpacingType = BaseRebarGroup.RebarGroupSpacingTypeEnum.SPACING_TYPE_TARGET_SPACE;
                        rg.Spacings.Add((double?)g["separacion"] ?? throw new ErrorPuente("falta «separacion» o «numero»"));
                    }
                    rg.Size = (string)g["tamano"]; rg.Grade = (string)g["grado"] ?? "A615-60";
                    rg.RadiusValues.Add(radio);
                    rg.StartHook = Gancho((string)g["gancho"], g, radio); rg.EndHook = Gancho((string)g["gancho"], g, radio);
                    rg.OnPlaneOffsets.Add(0.0); rg.FromPlaneOffset = 0.0;
                    rg.StartPointOffsetType = Reinforcement.RebarOffsetTypeEnum.OFFSET_TYPE_COVER_THICKNESS; rg.StartPointOffsetValue = 0.0;
                    rg.EndPointOffsetType = Reinforcement.RebarOffsetTypeEnum.OFFSET_TYPE_COVER_THICKNESS; rg.EndPointOffsetValue = 0.0;
                    r = rg;
                }
                else
                {
                    var sr = new SingleRebar();
                    foreach (var p in forma) sr.Polygon.Points.Add(new Point(p));
                    sr.Size = (string)g["tamano"]; sr.Grade = (string)g["grado"] ?? "A615-60";
                    sr.RadiusValues.Add(radio);
                    sr.StartHook = Gancho((string)g["gancho"], g, radio); sr.EndHook = Gancho((string)g["gancho"], g, radio);
                    sr.OnPlaneOffsets.Add(0.0);
                    sr.StartPointOffsetType = Reinforcement.RebarOffsetTypeEnum.OFFSET_TYPE_COVER_THICKNESS; sr.StartPointOffsetValue = 0.0;
                    sr.EndPointOffsetType = Reinforcement.RebarOffsetTypeEnum.OFFSET_TYPE_COVER_THICKNESS; sr.EndPointOffsetValue = 0.0;
                    r = sr;
                }
                r.Father = padre; r.Name = nombre; r.Class = (int?)g["clase"] ?? 2;
                if (!r.Insert()) throw new ErrorPuente("Tekla no insertó el grupo (¿tamaño o grado fuera del catálogo?)");
                creados++;
                barras += grupo ? r.GetRebarGeometries(false).Count : 1;
            }
            catch (Exception ex)
            {
                errores.Add(new JObject { ["i"] = i, ["nombre"] = (string)g["nombre"], ["error"] = ex.Message });
            }
            i++;
        }
        m.CommitChanges();
        return new JObject { ["borrados"] = borrados, ["creados"] = creados, ["barras"] = barras, ["errores"] = errores };
    }
}
