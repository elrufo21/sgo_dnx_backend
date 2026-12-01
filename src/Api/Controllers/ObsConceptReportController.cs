using System.Data;
using System.Globalization;
using Ecommerce.Api.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace Ecommerce.Api.Controllers;

[ApiController]
[Authorize]
[RequirePermission("VENTAS.VER")]
[Route("api/v1/[controller]")]
public sealed class ObsConceptReportController : ControllerBase
{
    private readonly IConfiguration _configuration;
    public ObsConceptReportController(IConfiguration configuration) => _configuration = configuration;

    [HttpGet]
    public async Task<IActionResult> Listar([FromQuery] DateOnly desde, [FromQuery] DateOnly hasta, [FromQuery] string? concepto, CancellationToken ct)
    {
        concepto = (concepto ?? "").Trim();
        if (desde == default || hasta == default || desde > hasta || hasta == DateOnly.MaxValue || concepto.Length is 0 or > 40)
            return BadRequest(new { mensaje = "Selecciona un concepto y un rango de fechas válido." });
        await using var con = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
        await con.OpenAsync(ct);
        await using var cmd = new SqlCommand("dbo.uspConceptosOBSWEB", con) { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.Add("@Concepto", SqlDbType.VarChar, 40).Value = concepto;
        cmd.Parameters.Add("@FechaInicio", SqlDbType.Date).Value = desde.ToDateTime(TimeOnly.MinValue);
        cmd.Parameters.Add("@FechaFin", SqlDbType.Date).Value = hasta.ToDateTime(TimeOnly.MinValue);
        var items = new List<object>();
        var conceptos = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(new {
                emision = Convert.ToDateTime(reader["Emision"], CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                documento = reader["Documento"]?.ToString()?.Trim() ?? "",
                notaId = Convert.ToInt64(reader["NotaId"], CultureInfo.InvariantCulture),
                concepto = reader["ConceptoOBS"]?.ToString()?.Trim() ?? "",
                codigo = reader["Codigo"]?.ToString()?.Trim() ?? "",
                cliente = reader["Cliente"]?.ToString()?.Trim() ?? "",
                total = Convert.ToDecimal(reader["Total"], CultureInfo.InvariantCulture),
                usuario = reader["Usuario"]?.ToString()?.Trim() ?? ""
            });
        if (await reader.NextResultAsync(ct))
            while (await reader.ReadAsync(ct))
                conceptos.Add(reader["Concepto"]?.ToString()?.Trim() ?? "");
        return Ok(new { items, conceptos });
    }
}
