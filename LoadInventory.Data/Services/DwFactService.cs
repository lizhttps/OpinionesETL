using Microsoft.EntityFrameworkCore;
using OpinionesETL.Data.Logging;
using OpinionesETL.Data.Models;
using OpinionesETL.Data.Models.DW;

namespace OpinionesETL.Data.Services;

public class DwFactService
{
    private const string NombreFuenteWeb = "Web";

    private static readonly Dictionary<string, string> MapaFuentes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["EncuestaInterna"] = "CSV",
        ["Facebook"]        = "Red Social",
        ["Instagram"]       = "Red Social",
        ["Twitter"]         = "Red Social",
    };

    private readonly CustomerReviewsDBContext _oltpContext;
    private readonly OpinionesDwContext _dwContext;
    private readonly IAppLogger<DwFactService> _logger;

    public DwFactService(
        CustomerReviewsDBContext oltpContext,
        OpinionesDwContext dwContext,
        IAppLogger<DwFactService> logger)
    {
        _oltpContext = oltpContext;
        _dwContext = dwContext;
        _logger = logger;
    }

    private record Candidato(
        string Origen, int IdOrigen, int? IdCliente, int IdProducto, DateOnly Fecha,
        string? Fuente, string? Comentario, int? Puntaje, string? Clasificacion);

    public async Task<EtlResult> LoadFactOpinionesAsync()
    {
        var result = new EtlResult { NombreTabla = "Fact_Opiniones" };

        try
        {
            _dwContext.ChangeTracker.Clear();

            // 1) Dimensiones en memoria (una sola consulta por dimensión)
            var clientes = (await _dwContext.DimClientes.AsNoTracking()
                .Select(c => c.IdCliente).ToListAsync()).ToHashSet();
            var productos = (await _dwContext.DimProducto.AsNoTracking()
                .Select(p => p.IdProducto).ToListAsync()).ToHashSet();

            var fechas = (await _dwContext.DimFecha.AsNoTracking().ToListAsync())
                .GroupBy(f => f.Fecha).ToDictionary(g => g.Key, g => g.First().IdFecha);

            var fuentes = (await _dwContext.DimFuente.AsNoTracking().ToListAsync())
                .GroupBy(f => f.TipoFuente.Trim().ToLowerInvariant())
                .ToDictionary(g => g.Key, g => g.First().IdFuente);

            var clasifs = (await _dwContext.DimClasificacion.AsNoTracking().ToListAsync())
                .GroupBy(c => c.Nombre.Trim().ToLowerInvariant())
                .ToDictionary(g => g.Key, g => g.First().IdClasificacion);

            // Fuente de las Web Reviews (no traen columna Fuente)
            string nombreWeb = fuentes.ContainsKey(NombreFuenteWeb.ToLowerInvariant())
                ? NombreFuenteWeb
                : fuentes.Keys.FirstOrDefault(k => k.Contains("web")) ?? NombreFuenteWeb;

            // 2) Candidatos de las tres fuentes del OLTP
            var candidatos = new List<Candidato>();

            foreach (var w in await _oltpContext.WebReviews.AsNoTracking().ToListAsync())
            {
                string? clasif = w.Rating >= 4 ? "Positiva" : w.Rating == 3 ? "Neutra" : "Negativa";
                candidatos.Add(new Candidato("WebReview", w.IdReview, w.IdCliente, w.IdProducto,
                    w.Fecha, nombreWeb, w.Comentario, w.Rating, clasif));
            }

            foreach (var s in await _oltpContext.Surveys.AsNoTracking().ToListAsync())
                candidatos.Add(new Candidato("Survey", s.IdOpinion, s.IdCliente, s.IdProducto,
                    s.Fecha, s.Fuente, s.Comentario, s.PuntajeSatisfaccion, s.Clasificacion));

            foreach (var c in await _oltpContext.SocialComments.AsNoTracking().ToListAsync())
                candidatos.Add(new Candidato("SocialComment", c.IdComment, c.IdCliente, c.IdProducto,
                    c.Fecha, c.Fuente, c.Comentario, null, null));

            // 3) Lo que ya existe en el fact: conteo por llave (para cargar solo lo nuevo)
            var existentes = (await _dwContext.FactOpiniones.AsNoTracking()
                .Select(f => new { f.IdCliente, f.IdProducto, f.IdFecha, f.IdFuente, f.Comentario })
                .ToListAsync())
                .GroupBy(f => Llave(f.IdCliente, f.IdProducto, f.IdFecha, f.IdFuente, f.Comentario))
                .ToDictionary(g => g.Key, g => g.Count());

            var vistos = new Dictionary<string, int>();
            var nuevos = new List<FactOpinion>();
            int yaCargados = 0;

            foreach (var c in candidatos)
            {
                result.RegistrosProcesados++;
                string id = $"{c.Origen} ID {c.IdOrigen}";

                // --- Validaciones / búsqueda de llaves sustitutas ---
                if (c.IdCliente.HasValue && !clientes.Contains(c.IdCliente.Value))
                {
                    Rechazar(result, $"{id}: cliente {c.IdCliente} no existe en Dim_Clientes.");
                    continue;
                }
                if (!productos.Contains(c.IdProducto))
                {
                    Rechazar(result, $"{id}: producto {c.IdProducto} no existe en Dim_Productos.");
                    continue;
                }
                if (!fechas.TryGetValue(c.Fecha, out int idFecha))
                {
                    Rechazar(result, $"{id}: fecha {c.Fecha:yyyy-MM-dd} no existe en Dim_Fecha.");
                    continue;
                }

                string fuenteOrigen = c.Fuente?.Trim() ?? string.Empty;
                string fuenteDim = MapaFuentes.TryGetValue(fuenteOrigen, out var mapeada) ? mapeada : fuenteOrigen;

                if (string.IsNullOrWhiteSpace(fuenteDim) ||
                    !fuentes.TryGetValue(fuenteDim.ToLowerInvariant(), out int idFuente))
                {
                    Rechazar(result, $"{id}: fuente '{c.Fuente}' no tiene correspondencia en Dim_Fuente.");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(c.Comentario))
                {
                    Rechazar(result, $"{id}: comentario vacío.");
                    continue;
                }
                if (c.Puntaje.HasValue && (c.Puntaje < 1 || c.Puntaje > 5))
                {
                    Rechazar(result, $"{id}: puntaje {c.Puntaje} fuera del rango 1-5.");
                    continue;
                }

                int? idClasif = null;
                if (!string.IsNullOrWhiteSpace(c.Clasificacion) &&
                    clasifs.TryGetValue(c.Clasificacion.Trim().ToLowerInvariant(), out int ic))
                    idClasif = ic;

                string comentario = c.Comentario.Trim();
                if (comentario.Length > 100) comentario = comentario[..100];

                // --- Solo lo necesario: omitir lo ya cargado ---
                string llave = Llave(c.IdCliente, c.IdProducto, idFecha, idFuente, comentario);
                vistos[llave] = vistos.GetValueOrDefault(llave) + 1;

                if (vistos[llave] <= existentes.GetValueOrDefault(llave))
                {
                    yaCargados++;
                    continue;
                }

                nuevos.Add(new FactOpinion
                {
                    IdCliente = c.IdCliente,
                    IdProducto = c.IdProducto,
                    IdFecha = idFecha,
                    IdFuente = idFuente,
                    IdClasificacion = idClasif,
                    Comentario = comentario,
                    PuntajeSatisfaccion = c.Puntaje
                });
            }

            // 4) Inserción
            if (nuevos.Count > 0)
            {
                await _dwContext.FactOpiniones.AddRangeAsync(nuevos);
                await _dwContext.SaveChangesAsync();
            }

            result.RegistrosInsertados = nuevos.Count;
            _logger.LogInfo($"Fact_Opiniones -> Leídos: {result.RegistrosProcesados}, Nuevos: {nuevos.Count}, " +
                            $"Ya cargados: {yaCargados}, Rechazados: {result.RegistrosRechazados}");
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error cargando Fact_Opiniones en el DataWarehouse.");
            throw;
        }
    }

    private static void Rechazar(EtlResult result, string motivo)
    {
        result.RegistrosRechazados++;
        result.MotivosRechazo.Add(motivo);
    }

    private static string Llave(int? cliente, int producto, int fecha, int fuente, string comentario) =>
        $"{cliente?.ToString() ?? "null"}|{producto}|{fecha}|{fuente}|{comentario.Trim().ToLowerInvariant()}";
}
