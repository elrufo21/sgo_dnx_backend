using System.Data;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Ecommerce.Api.Models;
using Ecommerce.Api.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace Ecommerce.Api.Controllers;

[ApiController]
[Route("api/v1/gre-remitente")]
[RequirePermission("VENTAS.GUIA_REMISION")]
public sealed class GreRemitenteController : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IConfiguration _configuration;

    public GreRemitenteController(IConfiguration configuration) => _configuration = configuration;

    [HttpGet]
    public async Task<IActionResult> Listar(CancellationToken ct)
    {
        if (!int.TryParse(User.FindFirstValue("companiaId"), out var companiaId) || companiaId <= 0)
            return Forbid();
        try
        {
            await using var connection = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
            await connection.OpenAsync(ct);
            await using var command = new SqlCommand("dbo.uspGreRemitenteListarWeb", connection) { CommandType = CommandType.StoredProcedure };
            command.Parameters.Add("@CompaniaId", SqlDbType.Int).Value = companiaId;
            await using var reader = await command.ExecuteReaderAsync(ct);
            var guias = new List<object>();
            while (await reader.ReadAsync(ct))
            {
                var guia = JsonSerializer.Deserialize<GreRemitenteWebRequest>(reader.GetString(5), JsonOptions);
                if (guia is null) return StatusCode(500, new { mensaje = "No se pudo leer una guía guardada." });
                guias.Add(new { id = reader.GetInt32(0), serie = reader.GetString(1), numero = reader.GetInt32(2),
                    estado = reader.GetString(3), creadoUtc = DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc),
                    destinatario = guia.Recipient, fechaTraslado = guia.DeliveryDate });
            }
            return Ok(guias);
        }
        catch (SqlException ex) when (ex.Number is 208 or 2812)
        {
            return StatusCode(503, new { mensaje = "El registro de guías todavía no está habilitado en la base de datos." });
        }
    }

    [HttpGet("{serie}/{numero}")]
    public async Task<IActionResult> Obtener(string serie, string numero, CancellationToken ct)
    {
        if (!int.TryParse(User.FindFirstValue("companiaId"), out var companiaId) || companiaId <= 0)
            return Forbid();

        if (!GreRemitenteWebRequest.Coincide(serie, @"\A[Tt][0-9]{3}\z") ||
            !GreRemitenteWebRequest.Coincide(numero, @"\A[0-9]{1,8}\z") ||
            !int.TryParse(numero, NumberStyles.None, CultureInfo.InvariantCulture, out var correlativo) || correlativo <= 0)
            return BadRequest(new { mensaje = "Ingrese una serie y un número válidos." });

        try
        {
            await using var connection = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
            await connection.OpenAsync(ct);
            await using var command = new SqlCommand("dbo.uspGreRemitenteObtenerWeb", connection) { CommandType = CommandType.StoredProcedure };
            DocumentoParametros(command, companiaId, serie.ToUpperInvariant(), correlativo);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                return NotFound(new { mensaje = "No se encontró la guía para esta compañía." });

            var guia = JsonSerializer.Deserialize<GreRemitenteWebRequest>(reader.GetString(3), JsonOptions);
            if (guia is null) return StatusCode(StatusCodes.Status500InternalServerError, new { mensaje = "No se pudo leer la guía guardada." });
            return Ok(new { id = reader.GetInt32(0), emisorRuc = reader.GetString(1), emisorNombre = reader.GetString(2), guia });
        }
        catch (SqlException ex) when (ex.Number is 208 or 2812)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { mensaje = "El registro de guías todavía no está habilitado en la base de datos." });
        }
    }

    [HttpPost]
    public async Task<IActionResult> Guardar([FromBody] GreRemitenteWebRequest guia, CancellationToken ct)
    {
        if (!int.TryParse(User.FindFirstValue("companiaId"), out var companiaId) || companiaId <= 0 ||
            !int.TryParse(User.FindFirstValue("userId"), out var usuarioId) || usuarioId <= 0)
            return Forbid();

        if (guia.Validar() is { } error)
            return BadRequest(new { mensaje = error });

        try
        {
            await using var connection = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
            await connection.OpenAsync(ct);
            await using var emisor = new SqlCommand("dbo.uspGreRemitenteEmisorWeb", connection) { CommandType = CommandType.StoredProcedure };
            emisor.Parameters.Add("@CompaniaId", SqlDbType.Int).Value = companiaId;
            string ruc;
            string nombre;
            await using (var reader = await emisor.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct) || reader.IsDBNull(0) || reader.IsDBNull(1))
                    return Conflict(new { mensaje = "Configure el RUC y la razón social de la empresa." });
                ruc = reader.GetString(0);
                nombre = reader.GetString(1);
            }

            if (!GreRemitenteWebRequest.Coincide(ruc, @"\A[0-9]{11}\z") || string.IsNullOrWhiteSpace(nombre))
                return Conflict(new { mensaje = "Configure el RUC y la razón social de la empresa." });

            var mismoRemitente = guia.RecipientSameAsSender == "SI";
            if (mismoRemitente != string.Equals(guia.RecipientDocument?.Trim(), ruc, StringComparison.Ordinal))
                return BadRequest(new { mensaje = "Revise si el destinatario es el mismo remitente." });

            var serie = guia.Serie!.ToUpperInvariant();
            var numero = int.Parse(guia.Number!, CultureInfo.InvariantCulture);
            var numeroDocumento = $"{serie}-{numero.ToString("D8", CultureInfo.InvariantCulture)}";
            var datos = JsonSerializer.Serialize(guia with
            {
                Serie = serie,
                Number = numero.ToString("D8", CultureInfo.InvariantCulture),
                Recipient = mismoRemitente ? nombre : guia.Recipient?.Trim(),
                RecipientDocument = guia.RecipientDocument?.Trim(),
                VehiclePlate = guia.VehiclePlate?.Trim(),
                DriverDocument = guia.M1Vehicle == "SI" ? null : guia.DriverDocument?.Trim()
            }, JsonOptions);

            try
            {
                await using var insertar = new SqlCommand("dbo.uspGreRemitenteGuardarWeb", connection) { CommandType = CommandType.StoredProcedure };
                DocumentoParametros(insertar, companiaId, serie, numero);
                insertar.Parameters.Add("@UsuarioId", SqlDbType.Int).Value = usuarioId;
                insertar.Parameters.Add("@EmisorRuc", SqlDbType.VarChar, 11).Value = ruc;
                insertar.Parameters.Add("@EmisorNombre", SqlDbType.NVarChar, 250).Value = nombre;
                insertar.Parameters.Add("@Datos", SqlDbType.NVarChar, -1).Value = datos;
                var id = (int)(await insertar.ExecuteScalarAsync(ct))!;
                return StatusCode(StatusCodes.Status201Created, new { id, numeroDocumento });
            }
            catch (SqlException ex) when (ex.Number is 2601 or 2627)
            {
                await using var consultar = new SqlCommand("dbo.uspGreRemitenteObtenerWeb", connection) { CommandType = CommandType.StoredProcedure };
                DocumentoParametros(consultar, companiaId, serie, numero);
                await using var reader = await consultar.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct) && string.Equals(reader.GetString(3), datos, StringComparison.Ordinal))
                    return Ok(new { id = reader.GetInt32(0), numeroDocumento });

                return Conflict(new { mensaje = $"La guía {numeroDocumento} ya existe con otros datos. Use otro número." });
            }
        }
        catch (SqlException ex) when (ex.Number is 208 or 2812)
        {
            return StatusCode(503, new { mensaje = "El registro de guías todavía no está habilitado en la base de datos." });
        }
    }

    private static void DocumentoParametros(SqlCommand command, int companiaId, string serie, int numero)
    {
        command.Parameters.Add("@CompaniaId", SqlDbType.Int).Value = companiaId;
        command.Parameters.Add("@Serie", SqlDbType.VarChar, 4).Value = serie;
        command.Parameters.Add("@Numero", SqlDbType.Int).Value = numero;
    }
}
