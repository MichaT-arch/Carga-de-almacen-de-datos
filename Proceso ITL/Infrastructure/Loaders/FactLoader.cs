using System.Data;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using OpinionesETL.Worker.Application.Configuration;
using OpinionesETL.Worker.Domain.Interfaces;

namespace OpinionesETL.Worker.Infrastructure.Loaders;

public class FactLoader : IFactLoader
{
    private readonly EtlSettings _settings;
    private readonly ILoggerService _logger;

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "para", "como", "pero", "porque", "desde", "hasta", "sobre", "entre", "esta", "este",
        "estos", "estas", "muy", "bien", "malo", "bueno", "tiene", "tienen", "hacer", "todo",
        "with", "that", "this", "from", "have", "they", "will", "would", "there", "their",
        "what", "about", "which", "when", "make", "like", "time", "just", "know", "take"
    };

    public FactLoader(IOptions<EtlSettings> settings, ILoggerService logger)
    {
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task<FactLoadResult> LoadFactsAsync(CancellationToken cancellationToken)
    {
        await using var conn = new SqlConnection(_settings.AnalyticalDbConnection);
        await conn.OpenAsync(cancellationToken);

        var existentesEnFact = await ObtenerIdsOrigenExistentesAsync(conn, cancellationToken);
        var clientesValidos = await ObtenerIdsIntAsync(conn, "SELECT IdCliente FROM dbo.Dim_Clientes;", cancellationToken);
        var productosValidos = await ObtenerIdsIntAsync(conn, "SELECT IdProducto FROM dbo.Dim_Productos;", cancellationToken);
        var tiemposValidos = await ObtenerIdsIntAsync(conn, "SELECT IdTiempo FROM dbo.Dim_Tiempo;", cancellationToken);
        var campanasValidas = await ObtenerIdsIntAsync(conn, "SELECT IdCampana FROM dbo.Dim_Campanas;", cancellationToken);
        var fuentesMap = await ObtenerMapaFuentesAsync(conn, cancellationToken);

        int defaultTiempo = tiemposValidos.Count > 0 ? tiemposValidos.Min() : int.Parse(DateTime.Today.ToString("yyyyMMdd"));
        int defaultFuente = fuentesMap.Values.FirstOrDefault(1);

        var stagingRows = await LeerStagingNecesarioAsync(conn, cancellationToken);

        int evaluados = stagingRows.Count;
        int omitidos = 0;
        var tablaFact = CrearDataTableFact();

        foreach (var row in stagingRows)
        {
            if (string.IsNullOrWhiteSpace(row.IdOpinionOrigen) || existentesEnFact.Contains(row.IdOpinionOrigen))
            {
                omitidos++;
                continue;
            }

            bool sinComentario = string.IsNullOrWhiteSpace(row.Comentario);
            bool sinPuntaje = !row.Puntaje.HasValue;
            if (sinComentario && sinPuntaje)
            {
                omitidos++;
                continue;
            }

            if (row.Puntaje.HasValue && (row.Puntaje.Value < 0m || row.Puntaje.Value > 10m))
            {
                omitidos++;
                continue;
            }

            int idCliente = ResolverLlaveEntera(row.IdClienteOrigen, clientesValidos, fallback: 0);
            int idProducto = ResolverLlaveEntera(row.IdProductoOrigen, productosValidos, fallback: 0);
            int idFuente = ResolverIdFuente(row.Fuente, fuentesMap, defaultFuente);

            DateTime fechaRef = row.Fecha ?? DateTime.Today;
            int idTiempoCandidato = (fechaRef.Year * 10000) + (fechaRef.Month * 100) + fechaRef.Day;
            int idTiempo = tiemposValidos.Contains(idTiempoCandidato) ? idTiempoCandidato : defaultTiempo;

            int? idCampana = ResolverCampana(row.Fuente, fechaRef, campanasValidas);

            var (clasificacion, esPositiva, esNegativa) = ClasificarSentimiento(row.Puntaje, row.Comentario);
            string? palabrasClave = ExtraerPalabrasClave(row.Comentario);
            string? comentarioLimpio = sinComentario ? null : row.Comentario!.Trim();

            tablaFact.Rows.Add(
                row.IdOpinionOrigen.Trim(),
                idCliente,
                idProducto,
                idFuente,
                idTiempo,
                (object?)idCampana ?? DBNull.Value,
                (object?)comentarioLimpio ?? DBNull.Value,
                clasificacion,
                (object?)row.Puntaje ?? DBNull.Value,
                (object?)palabrasClave ?? DBNull.Value,
                esPositiva,
                esNegativa);

            existentesEnFact.Add(row.IdOpinionOrigen);
        }

        if (tablaFact.Rows.Count > 0)
        {
            using var bulkCopy = new SqlBulkCopy(conn, SqlBulkCopyOptions.CheckConstraints, null)
            {
                DestinationTableName = "dbo.Fact_Opiniones",
                BatchSize = 500,
                BulkCopyTimeout = 120
            };

            bulkCopy.ColumnMappings.Add("IdOpinionOrigen", "IdOpinionOrigen");
            bulkCopy.ColumnMappings.Add("IdCliente", "IdCliente");
            bulkCopy.ColumnMappings.Add("IdProducto", "IdProducto");
            bulkCopy.ColumnMappings.Add("IdFuente", "IdFuente");
            bulkCopy.ColumnMappings.Add("IdTiempo", "IdTiempo");
            bulkCopy.ColumnMappings.Add("IdCampana", "IdCampana");
            bulkCopy.ColumnMappings.Add("Comentario", "Comentario");
            bulkCopy.ColumnMappings.Add("ClasificacionSentimiento", "ClasificacionSentimiento");
            bulkCopy.ColumnMappings.Add("PuntajeSatisfaccion", "PuntajeSatisfaccion");
            bulkCopy.ColumnMappings.Add("PalabrasClave", "PalabrasClave");
            bulkCopy.ColumnMappings.Add("EsPositiva", "EsPositiva");
            bulkCopy.ColumnMappings.Add("EsNegativa", "EsNegativa");

            await bulkCopy.WriteToServerAsync(tablaFact, cancellationToken);
        }

        _logger.LogInfo(
            $"[FactLoader] Evaluados en Staging: {evaluados} | Omitidos (ya cargados/inválidos): {omitidos} | " +
            $"Nuevos cargados en Fact_Opiniones: {tablaFact.Rows.Count}.");

        return new FactLoadResult(evaluados, omitidos, tablaFact.Rows.Count);
    }

    private static async Task<HashSet<string>> ObtenerIdsOrigenExistentesAsync(SqlConnection conn, CancellationToken ct)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const string sql = "SELECT IdOpinionOrigen FROM dbo.Fact_Opiniones WHERE IdOpinionOrigen IS NOT NULL;";
        await using var cmd = new SqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            set.Add(reader.GetString(0).Trim());
        }
        return set;
    }

    private static async Task<HashSet<int>> ObtenerIdsIntAsync(SqlConnection conn, string sql, CancellationToken ct)
    {
        var set = new HashSet<int>();
        await using var cmd = new SqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            set.Add(reader.GetInt32(0));
        }
        return set;
    }

    private static async Task<Dictionary<string, int>> ObtenerMapaFuentesAsync(SqlConnection conn, CancellationToken ct)
    {
        var mapa = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        const string sql = "SELECT IdFuente, TipoFuente, Canal FROM dbo.Dim_FuenteDatos ORDER BY IdFuente;";
        await using var cmd = new SqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            int id = reader.GetInt32(0);
            string tipo = reader.IsDBNull(1) ? "" : reader.GetString(1);
            string canal = reader.IsDBNull(2) ? "" : reader.GetString(2);

            if (!mapa.ContainsKey("DEFAULT")) mapa["DEFAULT"] = id;
            if (!mapa.ContainsKey("CSV") && (canal.Contains("Interno", StringComparison.OrdinalIgnoreCase) || tipo.Contains("CSV", StringComparison.OrdinalIgnoreCase) || tipo.Contains("Encuesta", StringComparison.OrdinalIgnoreCase)))
                mapa["CSV"] = id;
            if (!mapa.ContainsKey("DB") && (canal.Contains("Web", StringComparison.OrdinalIgnoreCase) || tipo.Contains("Web", StringComparison.OrdinalIgnoreCase) || tipo.Contains("Rese", StringComparison.OrdinalIgnoreCase)))
                mapa["DB"] = id;
            if (!mapa.ContainsKey("API") && (canal.Contains("Redes", StringComparison.OrdinalIgnoreCase) || tipo.Contains("Red", StringComparison.OrdinalIgnoreCase) || tipo.Contains("API", StringComparison.OrdinalIgnoreCase)))
                mapa["API"] = id;
        }
        return mapa;
    }

    private static async Task<List<StagingOpinionRow>> LeerStagingNecesarioAsync(SqlConnection conn, CancellationToken ct)
    {
        var lista = new List<StagingOpinionRow>();
        const string sql = @"
            SELECT IdOpinionOrigen, IdClienteOrigen, IdProductoOrigen, Fuente, Fecha, Comentario, Puntaje
            FROM dbo.Staging_Opiniones;";

        await using var cmd = new SqlCommand(sql, conn);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            lista.Add(new StagingOpinionRow(
                IdOpinionOrigen: reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                IdClienteOrigen: reader.IsDBNull(1) ? null : reader.GetString(1),
                IdProductoOrigen: reader.IsDBNull(2) ? null : reader.GetString(2),
                Fuente: reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                Fecha: reader.IsDBNull(4) ? null : reader.GetDateTime(4),
                Comentario: reader.IsDBNull(5) ? null : reader.GetString(5),
                Puntaje: reader.IsDBNull(6) ? null : reader.GetDecimal(6)));
        }
        return lista;
    }

    private static int ResolverLlaveEntera(string? valorOrigen, HashSet<int> llavesValidas, int fallback)
    {
        if (string.IsNullOrWhiteSpace(valorOrigen))
            return fallback;

        var match = Regex.Match(valorOrigen, @"\d+");
        if (match.Success && int.TryParse(match.Value, out int id) && llavesValidas.Contains(id))
            return id;

        return fallback;
    }

    private static int ResolverIdFuente(string fuenteStaging, Dictionary<string, int> fuentesMap, int fallback)
    {
        if (fuenteStaging.Contains("CSV", StringComparison.OrdinalIgnoreCase) && fuentesMap.TryGetValue("CSV", out int idCsv))
            return idCsv;
        if (fuenteStaging.Contains("BD_", StringComparison.OrdinalIgnoreCase) && fuentesMap.TryGetValue("DB", out int idDb))
            return idDb;
        if (fuenteStaging.Contains("API", StringComparison.OrdinalIgnoreCase) && fuentesMap.TryGetValue("API", out int idApi))
            return idApi;

        return fallback;
    }

    private static int? ResolverCampana(string fuente, DateTime fecha, HashSet<int> campanasValidas)
    {
        int candidata = 0;
        if (fecha.Month == 11 && campanasValidas.Contains(2)) candidata = 2;
        else if (fuente.Contains("CSV", StringComparison.OrdinalIgnoreCase) && campanasValidas.Contains(3)) candidata = 3;
        else if (fuente.Contains("API", StringComparison.OrdinalIgnoreCase) && campanasValidas.Contains(4)) candidata = 4;

        return campanasValidas.Contains(candidata) ? candidata : null;
    }

    private static (string Clasificacion, bool EsPositiva, bool EsNegativa) ClasificarSentimiento(decimal? puntaje, string? comentario)
    {
        if (puntaje.HasValue)
        {
            if (puntaje.Value >= 4.0m) return ("Positiva", true, false);
            if (puntaje.Value <= 2.0m) return ("Negativa", false, true);
            return ("Neutra", false, false);
        }

        if (!string.IsNullOrWhiteSpace(comentario))
        {
            string texto = comentario.ToLowerInvariant();
            if (texto.Contains("excelente") || texto.Contains("bueno") || texto.Contains("genial") ||
                texto.Contains("great") || texto.Contains("good") || texto.Contains("love"))
                return ("Positiva", true, false);

            if (texto.Contains("malo") || texto.Contains("pésimo") || texto.Contains("terrible") ||
                texto.Contains("error") || texto.Contains("bad") || texto.Contains("worst"))
                return ("Negativa", false, true);
        }

        return ("Neutra", false, false);
    }

    private static string? ExtraerPalabrasClave(string? comentario)
    {
        if (string.IsNullOrWhiteSpace(comentario))
            return null;

        var palabras = Regex.Matches(comentario.ToLowerInvariant(), @"[a-záéíóúñ]{5,}")
            .Select(m => m.Value)
            .Where(w => !StopWords.Contains(w))
            .Distinct()
            .Take(4)
            .ToList();

        if (palabras.Count == 0)
            return null;

        string resultado = string.Join(", ", palabras);
        return resultado.Length > 250 ? resultado[..250] : resultado;
    }

    private static DataTable CrearDataTableFact()
    {
        var dt = new DataTable();
        dt.Columns.Add("IdOpinionOrigen", typeof(string));
        dt.Columns.Add("IdCliente", typeof(int));
        dt.Columns.Add("IdProducto", typeof(int));
        dt.Columns.Add("IdFuente", typeof(int));
        dt.Columns.Add("IdTiempo", typeof(int));
        dt.Columns.Add("IdCampana", typeof(int));
        dt.Columns.Add("Comentario", typeof(string));
        dt.Columns.Add("ClasificacionSentimiento", typeof(string));
        dt.Columns.Add("PuntajeSatisfaccion", typeof(decimal));
        dt.Columns.Add("PalabrasClave", typeof(string));
        dt.Columns.Add("EsPositiva", typeof(bool));
        dt.Columns.Add("EsNegativa", typeof(bool));
        return dt;
    }

    private sealed record StagingOpinionRow(
        string IdOpinionOrigen,
        string? IdClienteOrigen,
        string? IdProductoOrigen,
        string Fuente,
        DateTime? Fecha,
        string? Comentario,
        decimal? Puntaje);
}