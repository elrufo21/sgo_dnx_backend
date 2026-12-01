using System.Data;
using System.Globalization;
using Ecommerce.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace Ecommerce.Api.Controllers;

[ApiController]
[Authorize]
[RequirePermission("CAJA.VER")]
[Route("api/v1/[controller]")]
public sealed class GeneralCashMovementsController : ControllerBase
{
    private readonly IConfiguration _configuration;
    public GeneralCashMovementsController(IConfiguration configuration) => _configuration = configuration;

    [HttpGet]
    public async Task<IActionResult> Listar([FromQuery] DateOnly desde, [FromQuery] DateOnly hasta, CancellationToken ct)
    {
        if (desde == default || hasta == default || desde > hasta || hasta == DateOnly.MaxValue)
            return BadRequest(new { mensaje = "Ingresa un rango de fechas válido." });

        await using var con = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
        await con.OpenAsync(ct);
        await using var cmd = new SqlCommand("dbo.uspListarArchivosWEB", con) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.Add("@FechaInicio", SqlDbType.Date).Value = desde.ToDateTime(TimeOnly.MinValue);
        cmd.Parameters.Add("@FechaFin", SqlDbType.Date).Value = hasta.ToDateTime(TimeOnly.MinValue);
        var items = new List<GeneralCashMovement>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var ruta = reader["RutaImagen"]?.ToString()?.Trim() ?? "";
            items.Add(new GeneralCashMovement(
                Convert.ToInt64(reader["DetalleId"], CultureInfo.InvariantCulture),
                reader["Movimiento"]?.ToString()?.Trim() ?? "",
                reader["Descripcion"]?.ToString()?.Trim() ?? "",
                Convert.ToDecimal(reader["Importe"], CultureInfo.InvariantCulture),
                reader["Encargado"]?.ToString()?.Trim() ?? "",
                ruta.StartsWith(@"\\", StringComparison.Ordinal) ? "" : ruta,
                ruta.StartsWith(@"\\", StringComparison.Ordinal) && !ruta.EndsWith(@"\file.png", StringComparison.OrdinalIgnoreCase)));
        }
        return Ok(new { items });
    }

    [HttpGet("{id:long}/imagen")]
    public async Task<IActionResult> Imagen(long id, CancellationToken ct)
    {
        if (id <= 0) return BadRequest();
        await using var con = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
        await con.OpenAsync(ct);
        await using var cmd = new SqlCommand("""
            SELECT d.RutaImagen FROM dbo.CajaDetalle d
            INNER JOIN dbo.Caja c ON c.CajaId = d.CajaId
            WHERE d.DetalleId = @Id AND d.NotaId = 0
              AND (d.DetalleMovimiento = 'SALIDA' OR (d.DetalleMovimiento = 'INGRESO' AND d.Vista = ''))
            """, con);
        cmd.Parameters.Add("@Id", SqlDbType.BigInt).Value = id;
        var ruta = (await cmd.ExecuteScalarAsync(ct))?.ToString()?.Trim() ?? "";
        var root = _configuration["LegacyPaymentImages:RootPath"];
        if (!ruta.StartsWith(@"\\", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(root))
            return NotFound(new { mensaje = "La imagen de escritorio no está disponible." });
        var index = ruta.IndexOf(@"\ArchivoSistema\ImagenesPagos\", StringComparison.OrdinalIgnoreCase);
        if (index < 0) return NotFound();
        var name = ruta[(index + @"\ArchivoSistema\ImagenesPagos\".Length)..];
        if (string.IsNullOrWhiteSpace(name) || name.Contains('\\') || name.Contains('/') || name == "." || name == ".." ||
            string.Equals(name, "file.png", StringComparison.OrdinalIgnoreCase)) return NotFound();
        var contentType = Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => "image/jpeg", ".png" => "image/png", ".webp" => "image/webp", ".gif" => "image/gif", _ => ""
        };
        if (contentType.Length == 0) return NotFound();
        var path = Path.Combine(root, name);
        if (!System.IO.File.Exists(path)) return NotFound(new { mensaje = "No se encontró la imagen del movimiento." });
        return PhysicalFile(Path.GetFullPath(path), contentType);
    }
}

public sealed record GeneralCashMovement(long Id, string Movimiento, string Descripcion, decimal Importe, string Encargado, string RutaImagen, bool ImagenEscritorio);
