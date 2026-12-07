using System.Net;
using Ecommerce.Api.Legacy;
using Ecommerce.Application.Contracts.Clientes;
using Ecommerce.Application.Contracts.Companias;
using Ecommerce.Application.Contracts.Infrastructure;
using Ecommerce.Application.Contracts.Lineas;
using Ecommerce.Application.Contracts.NotaPedido;
using Ecommerce.Application.Contracts.Productos;
using Ecommerce.Application.Models.ImageManagement;
using Ecommerce.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using System.Text.Json;
using Newtonsoft.Json.Linq;
using System.Data;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Linq;
using System.Security.Claims;
using BusinessEntities;
using Ecommerce.Api.Security;
using Ecommerce.Infrastructure.ImageLocal;

namespace Ecommerce.Api.Controllers;

[ApiController]
[Route("api/v1/[controller]")]
[RequirePermission("VENTAS.VER")]
public class NotaController : ControllerBase
{
    private enum ModoEnvioBaja
    {
        ResumenBoletas,
        ComunicacionBaja,
        MezclaNoSoportada
    }

    private enum EstadoResultadoSunat
    {
        MantenerPendiente,
        Rechazado
    }

    private enum ModoErrorForzado
    {
        Ninguno = 0,
        Http400 = 1,
        Http500 = 2,
        EnvioFallido = 3,
        Sunat1033 = 4,
        Sunat2116 = 5,
        Sunat2325 = 6,
        Sunat0109 = 7
    }

    private const long MaxCertificateSizeBytes = 2 * 1024 * 1024; // 2 MB
    private const decimal PorcentajeIgvDefault = 18m;
    private const int TipoProcesoPruebas = 3;
    private const int DecimalesSunatPrecioUnitario = 10;
    private const int DecimalesSunatMonto = 2;
    private const string CodigoSunatFacturaFallback = "50161509";
    private const string CodigoSunatBoletaFallback = "50161509";
    private const string CodigoSunatNotaCreditoFallback = "01010101";
    private const string DocuConceptoNotaCreditoDefault = "ANULACION DE LA OPERACION";
    private const string DocuAsociadoFacturaServicioOse = "FACTURA_SERVICIO_OSE";
    private const string DocuCondicionFacturaServicio = "SERVICIO";

    private const bool ForzarRechazoRealFacturaSoloCrearOrden = false;
    private const string HeaderErrorForzado = "X-Force-Error";
    private static readonly HashSet<string> AllowedCertificateExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".p12",
        ".pfx"
    };
    private static readonly HashSet<string> CodigosSunatRetornoBoletas = new(StringComparer.OrdinalIgnoreCase)
    {
        "0133",
        "0111",
        "133",
        "111",
        "109",
        "135",
        "0109",
        "2220",
        "2018",
        "100",
        "2223",
        "0135",
        "200",
        "2663"
    };

    private readonly INotaPedido _mediator;
    private readonly ICliente _clientes;
    private readonly ICompania _companias;
    private readonly IProducto _productos;
    private readonly ILinea _lineas;
    private readonly IConfiguration _configuration;
    private readonly ICpeGateway _cpeGateway;
    private readonly LocalCpeStorageService _cpeStorage;
    private readonly ILogger<NotaController> _logger;

    public NotaController(
        INotaPedido mediador,
        ICliente clientes,
        ICompania companias,
        IProducto productos,
        ILinea lineas,
        IConfiguration configuration,
        ICpeGateway cpeGateway,
        LocalCpeStorageService cpeStorage,
        ILogger<NotaController> logger)
    {
        _mediator = mediador;
        _clientes = clientes;
        _companias = companias;
        _productos = productos;
        _lineas = lineas;
        _configuration = configuration;
        _cpeGateway = cpeGateway;
        _cpeStorage = cpeStorage;
        _logger = logger;
    }

    private ModoErrorForzado ObtenerModoErrorForzado()
    {
        return ModoErrorForzado.Ninguno;
    }

    private static Dictionary<string, string> CrearRespuestaLegacyForzada(ModoErrorForzado modo, string endpoint)
    {
        if (modo == ModoErrorForzado.EnvioFallido)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["flg_rta"] = "0",
                ["mensaje"] = $"ERROR FORZADO ({endpoint}): simulación de fallo de envío a OSE/SUNAT.",
                ["cod_sunat"] = string.Empty,
                ["msj_sunat"] = "ERROR AL ENVIAR A LA SUNAT (FORZADO)",
                ["hash_cpe"] = string.Empty,
                ["hash_cdr"] = string.Empty,
                ["cdr_base64"] = string.Empty
            };
        }

        var (codigo, mensajeSunat) = modo switch
        {
            ModoErrorForzado.Sunat1033 => ("1033", "Número de comprobante ya fue informado anteriormente."),
            ModoErrorForzado.Sunat2116 => ("2116", "El tipo de documento modificado por la Nota de credito debe ser factura electronica o ticket."),
            ModoErrorForzado.Sunat2325 => ("2325", "El número de RUC del receptor no cumple con el formato esperado."),
            ModoErrorForzado.Sunat0109 => ("0109", "Se produjo un error SOAP al procesar la solicitud."),
            _ => ("9999", "Error forzado para pruebas.")
        };

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["flg_rta"] = "1",
            ["mensaje"] = $"RESPUESTA FORZADA ({endpoint}): SUNAT/OSE rechazó el documento.",
            ["cod_sunat"] = codigo,
            ["msj_sunat"] = mensajeSunat,
            ["hash_cpe"] = "HASH_CPE_FORZADO",
            ["hash_cdr"] = string.Empty,
            ["cdr_base64"] = string.Empty
        };
    }

    private static bool EsModoErrorSunatOEnvio(ModoErrorForzado modo)
    {
        return modo is ModoErrorForzado.EnvioFallido
            or ModoErrorForzado.Sunat1033
            or ModoErrorForzado.Sunat2116
            or ModoErrorForzado.Sunat2325
            or ModoErrorForzado.Sunat0109;
    }

    private Dictionary<string, string>? ObtenerRespuestaLegacyForzadaSiCorresponde(string endpoint)
    {
        var modo = ObtenerModoErrorForzado();
        if (!EsModoErrorSunatOEnvio(modo))
        {
            return null;
        }

        return CrearRespuestaLegacyForzada(modo, endpoint);
    }

    private bool TryAplicarErrorForzadoEnvioDocumento(string endpoint, out IActionResult? resultado)
    {
        resultado = null;
        var modo = ObtenerModoErrorForzado();
        if (modo == ModoErrorForzado.Ninguno)
        {
            return false;
        }

        if (modo == ModoErrorForzado.Http400)
        {
            resultado = BadRequest(new
            {
                ok = false,
                mensaje = $"Error forzado ({endpoint}): BadRequest de prueba.",
                errores = new[] { "Simulación de error habilitada por header X-Force-Error." }
            });
            return true;
        }

        if (modo == ModoErrorForzado.Http500)
        {
            resultado = StatusCode(
                (int)HttpStatusCode.InternalServerError,
                NormalizarRespuestaFactura(null, $"Error forzado ({endpoint}): InternalServerError de prueba."));
            return true;
        }
        
        return false;
    }

    private bool TryAplicarErrorForzadoResumen(string endpoint, out IActionResult? resultado)
    {
        resultado = null;
        var modo = ObtenerModoErrorForzado();
        if (modo == ModoErrorForzado.Ninguno)
        {
            return false;
        }

        if (modo == ModoErrorForzado.Http400)
        {
            resultado = BadRequest(new
            {
                ok = false,
                mensaje = $"Error forzado ({endpoint}): BadRequest de prueba.",
                errores = new[] { "Simulación de error habilitada por header X-Force-Error." }
            });
            return true;
        }

        if (modo == ModoErrorForzado.Http500)
        {
            resultado = StatusCode(
                (int)HttpStatusCode.InternalServerError,
                NormalizarRespuestaResumen(null, $"Error forzado ({endpoint}): InternalServerError de prueba."));
            return true;
        }
        
        return false;
    }

    private bool TryAplicarErrorForzadoAnulacionBoleta(AnularBoletaIndividualRequest _, out IActionResult? resultado)
    {
        resultado = null;
        var modo = ObtenerModoErrorForzado();
        if (modo == ModoErrorForzado.Ninguno)
        {
            return false;
        }

        if (modo == ModoErrorForzado.Http400)
        {
            resultado = BadRequest(new
            {
                ok = false,
                mensaje = "Error forzado (boleta/anular-individual): BadRequest de prueba."
            });
            return true;
        }

        if (modo == ModoErrorForzado.Http500)
        {
            resultado = StatusCode((int)HttpStatusCode.InternalServerError, new
            {
                ok = false,
                mensaje = "Error forzado (boleta/anular-individual): InternalServerError de prueba."
            });
            return true;
        }
        
        return false;
    }

    [Authorize]
    [HttpGet("lista-cadena", Name = "GetNotaListString")]
    [ProducesResponseType(typeof(string), (int)HttpStatusCode.OK)]
    public async Task<ActionResult<string>> ListarNotaCadena(
        [FromQuery] DateTime? fechaInicio,
        [FromQuery] DateTime? fechaFin,
        CancellationToken cancellationToken = default)
    {
        if (!fechaInicio.HasValue || !fechaFin.HasValue)
        {
            return BadRequest("Debe enviar fechaInicio y fechaFin en formato YYYY-MM-DD.");
        }

        if (fechaInicio.Value.Date > fechaFin.Value.Date)
        {
            return BadRequest("fechaInicio no puede ser mayor que fechaFin.");
        }

        return Ok(await _mediator.ListarCadenaAsync(fechaInicio.Value, fechaFin.Value, cancellationToken));
    }

    [AllowAnonymous]
    [HttpGet("list", Name = "GetNotaList")]
    [ProducesResponseType(typeof(IReadOnlyList<EListaNota>), (int)HttpStatusCode.OK)]
    public async Task<ActionResult<IReadOnlyList<EListaNota>>> ListarNota(
        [FromQuery] DateTime? fechaInicio,
        [FromQuery] DateTime? fechaFin,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        if (!fechaInicio.HasValue || !fechaFin.HasValue)
        {
            return BadRequest("Debe enviar fechaInicio y fechaFin en formato YYYY-MM-DD.");
        }

        if (fechaInicio.Value.Date > fechaFin.Value.Date)
        {
            return BadRequest("fechaInicio no puede ser mayor que fechaFin.");
        }

        return Ok(await _mediator.ListarAsync(fechaInicio.Value, fechaFin.Value, page, pageSize, cancellationToken));
    }

    [AllowAnonymous]
    [HttpGet("crud", Name = "GetNotaPedidoCrud")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> ListarNotaCrud(
        [FromQuery] string? estado = null,
        [FromQuery] DateTime? fechaInicio = null,
        [FromQuery] DateTime? fechaFin = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        var items = await _mediator.ListarCrudAsync(estado, fechaInicio, fechaFin, page, pageSize, cancellationToken);
        var total = await _mediator.ContarCrudAsync(estado, fechaInicio, fechaFin, cancellationToken);
        return Ok(new { items, total });
    }

    [AllowAnonymous]
    [HttpGet("{id:long}", Name = "GetNotaPedidoById")]
    [ProducesResponseType(typeof(NotaPedido), (int)HttpStatusCode.OK)]
    public async Task<ActionResult<NotaPedido?>> ObtenerNotaPedido(long id, CancellationToken cancellationToken)
    {
        var nota = await _mediator.ObtenerPorIdAsync(id, cancellationToken);
        if (nota is null) return NotFound();
        return Ok(nota);
    }

    [AllowAnonymous]
    [HttpGet("{notaId:long}/archivos-cpe", Name = "GetNotaArchivosCpe")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> ObtenerArchivosCpe(long notaId, CancellationToken cancellationToken)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, new { ok = false, mensaje = "No se encontró la cadena de conexión." });
        }

        const string sql = """
            SELECT TOP (1) d.DocuId,
                   ISNULL(d.DocuHash, '') AS DocuHash,
                   ISNULL(w.DocuXmlUrl, '') AS XmlUrl,
                   ISNULL(w.DocuCdrUrl, '') AS CdrUrl
            FROM DocumentoVenta d
            LEFT JOIN DocumentoVentaCpeWeb w ON w.DocuId = d.DocuId
            WHERE d.NotaId = @NotaId
              AND d.TipoCodigo IN ('01', '03')
            ORDER BY d.DocuId DESC;
            """;

        await using var con = new SqlConnection(connectionString);
        await using var cmd = new SqlCommand(sql, con);
        cmd.Parameters.AddWithValue("@NotaId", notaId);
        await con.OpenAsync(cancellationToken);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return NotFound(new { ok = false, mensaje = "No se encontraron archivos CPE para la venta." });
        }

        return Ok(new
        {
            ok = true,
            docuId = Convert.ToInt64(reader["DocuId"], CultureInfo.InvariantCulture),
            docuHash = reader["DocuHash"]?.ToString()?.Trim() ?? string.Empty,
            xmlUrl = reader["XmlUrl"]?.ToString()?.Trim() ?? string.Empty,
            cdrUrl = reader["CdrUrl"]?.ToString()?.Trim() ?? string.Empty
        });
    }

    [AllowAnonymous]
    [HttpGet("sp/{id:long}", Name = "GetNotaPedidoByStoredProcedure")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> ObtenerNotaPedidoSp(long id, CancellationToken cancellationToken)
    {
        var resultado = await _mediator.ObtenerNotaPedidoSpAsync(id, cancellationToken);
        if (string.Equals(resultado, "FORMATO_INVALIDO", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { resultado });
        }

        if (string.IsNullOrWhiteSpace(resultado) || resultado == "~")
        {
            return NotFound(new { resultado = "~" });
        }

        var estadoSunat = ExtraerEstadoSunatDesdeResultadoSp(resultado);
        return Ok(new
        {
            resultado,
            estadoSunat
        });
    }

    [AllowAnonymous]
    [HttpPost("lista-documentos", Name = "GetListaDocumentos")]
    [ProducesResponseType(typeof(string), (int)HttpStatusCode.OK)]
    public async Task<IActionResult> ListarDocumentos([FromBody] ListaDocumentosRequest request, CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Data))
        {
            return BadRequest("Data es requerido.");
        }

        var resultado = await _mediator.ListarDocumentosAsync(request.Data, cancellationToken);
        return Content(resultado, "text/plain");
    }

    [AllowAnonymous]
    [HttpGet("ld-documentos", Name = "GetLdDocumentos")]
    [ProducesResponseType(typeof(string), (int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    public async Task<IActionResult> ListarLdDocumentos(
        [FromQuery] DateTime? fechaInicio,
        [FromQuery] DateTime? fechaFin,
        CancellationToken cancellationToken)
    {
        if (!fechaInicio.HasValue || !fechaFin.HasValue)
        {
            return BadRequest("Debe enviar ambos parámetros: fechaInicio y fechaFin.");
        }

        if (fechaInicio.Value.Date > fechaFin.Value.Date)
        {
            return BadRequest("fechaInicio no puede ser mayor a fechaFin.");
        }

        var resultado = await _mediator.ListarLdDocumentosRangoAsync(fechaInicio.Value.Date, fechaFin.Value.Date, cancellationToken);
        return Content(resultado, "text/plain");
    }

    [AllowAnonymous]
    [HttpPost("ld-documentos", Name = "GetLdDocumentosLegacy")]
    [ProducesResponseType(typeof(string), (int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    public async Task<IActionResult> ListarLdDocumentosLegacy([FromBody] LdDocumentosLegacyRequest? request, CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Data))
        {
            return BadRequest("Data es requerido en formato MM/dd/yyyy|MM/dd/yyyy.");
        }

        if (!TryObtenerRangoDesdeData(request.Data, out var fechaInicio, out var fechaFin, out var error))
        {
            return BadRequest(error);
        }

        var resultado = await _mediator.ListarLdDocumentosRangoAsync(fechaInicio, fechaFin, cancellationToken);
        return Content(resultado, "text/plain");
    }

    [AllowAnonymous]
    [HttpPost("lista-bajas", Name = "GetListaBajas")]
    [ProducesResponseType(typeof(string), (int)HttpStatusCode.OK)]
    public async Task<IActionResult> ListarBajas([FromBody] ListaBajasRequest request, CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Data))
        {
            return BadRequest("Data es requerido.");
        }

        var resultado = await _mediator.ListarBajasAsync(request.Data, cancellationToken);
        return Content(resultado, "text/plain");
    }

    [AllowAnonymous]
    [HttpPost("anular-documento", Name = "AnularDocumento")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    public async Task<IActionResult> AnularDocumento([FromBody] AnularDocumentoRequest? request, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Payload requerido."
            });
        }

        var listaOrden = string.IsNullOrWhiteSpace(request.ListaOrden)
            ? request.Data
            : request.ListaOrden;
        if (!string.IsNullOrWhiteSpace(listaOrden) &&
            long.TryParse(listaOrden.Split('|', 2)[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var docuId) &&
            docuId > 0)
        {
            var origen = await ObtenerOrigenNotaCreditoDesdeBdAsync(
                new EnviarFacturaRequest { DOCU_ID = docuId }, cancellationToken);
            if (origen is not null)
            {
                var bloqueo = await ObtenerBloqueoAnulacionConfiguradaAsync(origen, cancellationToken);
                if (bloqueo is not null)
                {
                    return BadRequest(new { ok = false, mensaje = bloqueo });
                }
            }
        }

        var resultado = string.IsNullOrWhiteSpace(listaOrden)
            ? "error: ListaOrden es requerido."
            : await _mediator.AnularDocumentoAsync(listaOrden.Trim(), cancellationToken);
        if (resultado.StartsWith("error", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = resultado
            });
        }

        return Ok(new
        {
            ok = string.Equals(resultado, "true", StringComparison.OrdinalIgnoreCase),
            resultado
        });
    }

    [AllowAnonymous]
    [HttpPost("anular/validar", Name = "ValidarAnulacionDocumento")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    [ProducesResponseType((int)HttpStatusCode.NotFound)]
    public async Task<IActionResult> ValidarAnulacionDocumento(
        [FromBody] AnularBoletaIndividualRequest? request,
        CancellationToken cancellationToken)
    {
        if (request is null || (!request.DOCU_ID.HasValue || request.DOCU_ID.Value <= 0) &&
            string.IsNullOrWhiteSpace(request.NRO_DOCUMENTO_MODIFICA))
        {
            return BadRequest(new { ok = false, mensaje = "Debe enviar DOCU_ID o NRO_DOCUMENTO_MODIFICA." });
        }

        var origen = await ObtenerOrigenNotaCreditoDesdeBdAsync(
            new EnviarFacturaRequest
            {
                DOCU_ID = request.DOCU_ID,
                NRO_DOCUMENTO_MODIFICA = request.NRO_DOCUMENTO_MODIFICA
            },
            cancellationToken);
        if (origen is null)
        {
            return NotFound(new { ok = false, mensaje = "No se encontró el documento a validar." });
        }

        var bloqueo = await ObtenerBloqueoAnulacionConfiguradaAsync(origen, cancellationToken);
        return Ok(new { ok = true, permite_anular = bloqueo is null, mensaje = bloqueo });
    }

    [AllowAnonymous]
    [HttpPost("boleta/anular-individual", Name = "AnularBoletaIndividualLocal")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    [ProducesResponseType((int)HttpStatusCode.NotFound)]
    [ProducesResponseType((int)HttpStatusCode.Conflict)]
    public async Task<IActionResult> AnularBoletaIndividualLocal(
        [FromBody] AnularBoletaIndividualRequest? request,
        [FromQuery] bool soloValidar,
        CancellationToken cancellationToken)
    {
        var boletaSolicitada = string.Empty;
        if (request is null)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Payload requerido."
            });
        }

        if (TryAplicarErrorForzadoAnulacionBoleta(request, out var respuestaForzadaAnulacion))
        {
            return respuestaForzadaAnulacion!;
        }

        if ((!request.DOCU_ID.HasValue || request.DOCU_ID.Value <= 0) &&
            string.IsNullOrWhiteSpace(request.NRO_DOCUMENTO_MODIFICA))
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Debe enviar DOCU_ID o NRO_DOCUMENTO_MODIFICA para identificar la boleta."
            });
        }
        boletaSolicitada = (request.NRO_DOCUMENTO_MODIFICA ?? string.Empty).Trim();

        var requestBusqueda = new EnviarFacturaRequest
        {
            DOCU_ID = request.DOCU_ID,
            NRO_DOCUMENTO_MODIFICA = request.NRO_DOCUMENTO_MODIFICA
        };

        var origen = await ObtenerOrigenNotaCreditoDesdeBdAsync(requestBusqueda, cancellationToken);
        if (origen is null)
        {
            return NotFound(new
            {
                ok = false,
                mensaje = "No se encontró la boleta a anular (DOCU_ID/NRO_DOCUMENTO_MODIFICA)."
            });
        }

        if (!string.Equals(origen.TipoCodigo, "03", StringComparison.Ordinal))
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "El documento encontrado no corresponde a una boleta."
            });
        }

        if (string.Equals(origen.Estado, "ANULADO", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(origen.Estado, "BAJA", StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new
            {
                ok = false,
                mensaje = "La boleta ya se encuentra ANULADA/BAJA."
            });
        }

        if (EsPagoVariosPagado(origen))
        {
            return Conflict(new { ok = false, mensaje = "No se puede anular una venta PAGO/VARIOS que ya fue pagada." });
        }

        var bloqueo = await ObtenerBloqueoAnulacionConfiguradaAsync(origen, cancellationToken);
        if (bloqueo is not null)
        {
            return Conflict(new { ok = false, mensaje = bloqueo });
        }

        var listaOrden = ConstruirListaOrdenAnulacionBoleta(origen);
        if (soloValidar)
        {
            return Ok(new
            {
                ok = true,
                mensaje = "Anulación local construida sin enviar a SUNAT/OSE.",
                docu_id_boleta = origen.DocuId,
                boleta = boletaSolicitada,
                estado_sunat_actual = origen.EstadoSunat,
                requiere_resumen_baja = EsDocumentoAceptadoParaBajaBoleta(origen),
                lista_orden = listaOrden
            });
        }

        try
        {
            var resultado = await _mediator.AnularDocumentoAsync(listaOrden, cancellationToken);
            if (resultado.StartsWith("error", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest(new
                {
                    ok = false,
                    mensaje = resultado
                });
            }

            return Ok(new
            {
                ok = string.Equals(resultado, "true", StringComparison.OrdinalIgnoreCase),
                mensaje = "Boleta anulada.",
                docu_id_boleta = origen.DocuId,
                boleta = $"{origen.Serie}-{origen.Numero}".Trim('-'),
                estado_sunat_anterior = origen.EstadoSunat,
                requiere_resumen_baja = EsDocumentoAceptadoParaBajaBoleta(origen),
                resultado
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Error al anular boleta localmente. DOCU_ID={DocuId}, NRO_DOCUMENTO_MODIFICA={NroDocumentoModifica}",
                request.DOCU_ID,
                request.NRO_DOCUMENTO_MODIFICA);

            return StatusCode((int)HttpStatusCode.InternalServerError, new
            {
                ok = false,
                mensaje = $"Error al anular la boleta localmente: {ex.Message}"
            });
        }
    }

    [AllowAnonymous]
    [HttpPost("factura/anular-individual", Name = "AnularFacturaIndividualConNotaCredito")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    [ProducesResponseType((int)HttpStatusCode.NotFound)]
    [ProducesResponseType((int)HttpStatusCode.Conflict)]
    public async Task<IActionResult> AnularFacturaIndividualConNotaCredito(
        [FromBody] AnularBoletaIndividualRequest? request,
        [FromQuery] bool soloValidar,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest(new { ok = false, mensaje = "Payload requerido." });
        }

        if ((!request.DOCU_ID.HasValue || request.DOCU_ID.Value <= 0) &&
            string.IsNullOrWhiteSpace(request.NRO_DOCUMENTO_MODIFICA))
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Debe enviar DOCU_ID o NRO_DOCUMENTO_MODIFICA para identificar la factura."
            });
        }

        EnviarFacturaRequest? requestNc;
        int statusCode;
        string mensajePreparacion;
        try
        {
            (requestNc, statusCode, mensajePreparacion) = await ConstruirRequestAnulacionDocumentoIndividualAsync(request, "01", cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al preparar la NC de anulación. DOCU_ID={DocuId}", request.DOCU_ID);
            return StatusCode((int)HttpStatusCode.InternalServerError, new
            {
                ok = false,
                mensaje = "No se pudo preparar la nota de crédito de anulación.",
                detalle = ex.Message
            });
        }

        if (requestNc is null)
        {
            return StatusCode(statusCode, new { ok = false, mensaje = mensajePreparacion });
        }

        var errores = ValidarRequestNotaCredito(NormalizarRequestNotaCredito(requestNc));
        if (errores.Count > 0)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "No se pudo construir una nota de crédito válida para anular la factura.",
                errores
            });
        }

        if (soloValidar)
        {
            return Ok(new
            {
                ok = true,
                mensaje = "La nota de crédito se construyó correctamente. No se envió a SUNAT/OSE.",
                factura = requestNc.NRO_DOCUMENTO_MODIFICA,
                nota_credito = requestNc.NRO_COMPROBANTE,
                total = requestNc.TOTAL,
                items = requestNc.detalle?.Count ?? 0
            });
        }

        var bloqueoCaja = await ValidarReversaCajaFacturaAsync(requestNc.DOCU_ID ?? 0, cancellationToken);
        if (bloqueoCaja is not null)
            return Conflict(new { ok = false, mensaje = bloqueoCaja });

        var tipoProceso = ParseTipoProceso(requestNc.TIPO_PROCESO);
        if (!tipoProceso.HasValue || tipoProceso.Value < 1 || tipoProceso.Value > 3)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "TIPO_PROCESO inválido para enviar la nota de crédito."
            });
        }

        try
        {
            var respuestaSunat = await EjecutarEnvioNotaCreditoAsync(requestNc, tipoProceso.Value, cancellationToken, revertirCajaFactura: true);
            var aceptado = string.Equals(
                ObtenerValorNormalizadoRespuesta(respuestaSunat, "aceptado"),
                "true",
                StringComparison.OrdinalIgnoreCase);

            if (!aceptado)
            {
                return StatusCode((int)HttpStatusCode.Conflict, new
                {
                    ok = false,
                    mensaje = "SUNAT/OSE rechazó la nota de crédito.",
                    factura = request.NRO_DOCUMENTO_MODIFICA,
                    nota_credito = requestNc.NRO_COMPROBANTE,
                    cod_sunat = ObtenerValorNormalizadoRespuesta(respuestaSunat, "cod_sunat"),
                    msj_sunat = ObtenerValorNormalizadoRespuesta(respuestaSunat, "msj_sunat"),
                    sunat = respuestaSunat
                });
            }

            var registro = respuestaSunat.GetType().GetProperty("registro_bd")?.GetValue(respuestaSunat);
            var registroOk = string.Equals(ObtenerValorNormalizadoRespuesta(respuestaSunat, "registro_bd_ok"), "true", StringComparison.OrdinalIgnoreCase);
            var estadoOk = registro is not null && string.Equals(ObtenerValorNormalizadoRespuesta(registro, "estado_documento_modificado"), "true", StringComparison.OrdinalIgnoreCase);
            if (!registroOk || !estadoOk)
            {
                return StatusCode((int)HttpStatusCode.Conflict, new
                {
                    ok = false,
                    codigo = "NC_ACEPTADA_REGISTRO_PENDIENTE",
                    mensaje = "OSE aceptó la nota de crédito, pero no se confirmó la anulación en el sistema. No vuelvas a enviarla; solicita regularización.",
                    factura = request.NRO_DOCUMENTO_MODIFICA,
                    nota_credito = requestNc.NRO_COMPROBANTE,
                    sunat = respuestaSunat
                });
            }

            return Ok(new
            {
                ok = true,
                mensaje = "Se generó y envió la nota de crédito para anular la factura.",
                factura = request.NRO_DOCUMENTO_MODIFICA,
                nota_credito = requestNc.NRO_COMPROBANTE,
                sunat = respuestaSunat
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error al anular factura individual via NC. DOCU_ID={DocuId}", requestNc.DOCU_ID);
            return StatusCode((int)HttpStatusCode.InternalServerError, new
            {
                ok = false,
                mensaje = $"Error al anular la factura vía nota de crédito: {ex.Message}"
            });
        }
    }

    [AllowAnonymous]
    [HttpPost("factura/anular-individual/registrar-aceptada", Name = "RegistrarFacturaAnuladaAceptada")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    public async Task<IActionResult> RegistrarFacturaAnuladaAceptada(
        [FromBody] AnularBoletaIndividualRequest? request,
        CancellationToken cancellationToken)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.NRO_COMPROBANTE))
        {
            return BadRequest(new { ok = false, mensaje = "DOCU_ID/NRO_DOCUMENTO_MODIFICA y NRO_COMPROBANTE son requeridos." });
        }

        var (notaCredito, statusCode, mensaje) = await ConstruirRequestAnulacionDocumentoIndividualAsync(request, "01", cancellationToken, true);
        if (notaCredito is null)
        {
            return StatusCode(statusCode, new { ok = false, mensaje });
        }

        notaCredito = NormalizarRequestNotaCredito(notaCredito);
        notaCredito.NRO_COMPROBANTE = request.NRO_COMPROBANTE.Trim();
        var registro = await RegistrarNotaCreditoEnBaseDatosAsync(
            notaCredito,
            new Dictionary<string, string>
            {
                ["cod_sunat"] = "0",
                ["msj_sunat"] = request.MSJ_SUNAT?.Trim() ?? "Nota de crédito aceptada por SUNAT/OSE.",
                ["hash_cpe"] = request.HASH_CPE?.Trim() ?? string.Empty
            },
            cancellationToken, revertirCajaFactura: true);

        var ok = string.Equals(ObtenerValorNormalizadoRespuesta(registro, "ok"), "true", StringComparison.OrdinalIgnoreCase)
            && string.Equals(ObtenerValorNormalizadoRespuesta(registro, "estado_documento_modificado"), "true", StringComparison.OrdinalIgnoreCase);
        return ok ? Ok(registro) : Conflict(new { ok = false, codigo = "NC_ACEPTADA_REGISTRO_PENDIENTE", mensaje = "No se confirmó la anulación local. No vuelvas a enviar la nota de crédito; solicita regularización.", registro });
    }

    [AllowAnonymous]
    [HttpPost("resumen/registrar", Name = "RegistrarResumenBoletas")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    [ProducesResponseType((int)HttpStatusCode.NotFound)]
    public async Task<IActionResult> RegistrarResumenBoletas([FromBody] RegistrarResumenBoletasRequest? request, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest("Payload requerido.");
        }

        var listaOrden = string.IsNullOrWhiteSpace(request.ListaOrden)
            ? request.Data
            : request.ListaOrden;

        if (string.IsNullOrWhiteSpace(listaOrden))
        {
            return BadRequest("ListaOrden es requerido.");
        }

        var resultado = await _mediator.RegistrarResumenBoletasAsync(listaOrden.Trim(), cancellationToken);
        if (string.IsNullOrWhiteSpace(resultado))
        {
            return Ok(new
            {
                ok = true,
                mensaje = "Procedimiento ejecutado, pero no devolvió payload de salida.",
                resultado = "~"
            });
        }

        if (resultado == "~")
        {
            return Ok(new
            {
                ok = true,
                mensaje = "Procedimiento ejecutado. El SP devolvió '~' en el SELECT final.",
                resultado
            });
        }

        return Content(resultado, "text/plain");
    }

    [AllowAnonymous]
    [HttpGet("resumen/fecha", Name = "GetResumenPorFecha")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    [ProducesResponseType((int)HttpStatusCode.NotFound)]
    public async Task<IActionResult> ObtenerResumenPorFecha(
        [FromQuery] DateTime? fechaInicio,
        [FromQuery] DateTime? fechaFin,
        CancellationToken cancellationToken)
    {
        if (!fechaInicio.HasValue || !fechaFin.HasValue)
        {
            return BadRequest("Debe enviar fechaInicio y fechaFin en formato YYYY-MM-DD.");
        }

        if (fechaInicio.Value.Date > fechaFin.Value.Date)
        {
            return BadRequest("fechaInicio no puede ser mayor que fechaFin.");
        }

        var resultado = await _mediator.ResumenPorFechaAsync(fechaInicio.Value.Date, fechaFin.Value.Date, cancellationToken);
        if (string.IsNullOrWhiteSpace(resultado) || resultado == "~")
        {
            return NotFound(new { resultado = "~" });
        }

        return Content(resultado, "text/plain");
    }

    [AllowAnonymous]
    [HttpGet("resumen/secuencia/{companiaId}", Name = "GetSecuenciaResumen")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> TraerSecuenciaResumen(string companiaId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(companiaId))
        {
            return BadRequest("CompaniaId es requerido.");
        }

        var resultado = await _mediator.TraerSecuenciaResumenAsync(companiaId.Trim(), cancellationToken);
        return Ok(new { secuencia = resultado });
    }

    [AllowAnonymous]
    [HttpPost("resumen/inyectar-secuencia", Name = "InjectSecuenciaResumen")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> InyectarSecuenciaResumen([FromBody] JsonElement body, CancellationToken cancellationToken)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return BadRequest("Se requiere un JSON objeto.");
        }

        dynamic payload = JObject.Parse(body.GetRawText());
        var companiaId = GetFirstString(payload, "COMPANIA_ID", "CompaniaId", "companiaId");
        if (string.IsNullOrWhiteSpace(companiaId))
        {
            return BadRequest("COMPANIA_ID es requerido.");
        }

        var secuencia = await _mediator.TraerSecuenciaResumenAsync(companiaId.Trim(), cancellationToken);
        if (string.IsNullOrWhiteSpace(secuencia))
        {
            secuencia = "1";
        }

        payload["SECUENCIA"] = secuencia;

        var jsonFinal = payload.ToString(Newtonsoft.Json.Formatting.None);
        Console.WriteLine(jsonFinal);

        return Ok(payload);
    }

    [AllowAnonymous]
    [HttpPost("resumen/enviar-baja", Name = "EnviarResumenBaja")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    [ProducesResponseType((int)HttpStatusCode.InternalServerError)]
    public async Task<IActionResult> EnviarResumenBaja([FromBody] EnviarResumenBoletasRequest? request, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Payload requerido.",
                errores = new[] { "El body del request es obligatorio." }
            });
        }

        if (TryAplicarErrorForzadoResumen("resumen/enviar-baja", out var respuestaForzadaResumenBaja))
        {
            return respuestaForzadaResumenBaja!;
        }

        var requestBaja = NormalizarRequestParaBaja(request);
        var modoEnvio = ResolverModoEnvioBaja(requestBaja);

        if (modoEnvio == ModoEnvioBaja.MezclaNoSoportada)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "No se puede enviar en un mismo lote boletas y documentos de baja RA.",
                errores = new[]
                {
                    "Si vas a anular boletas (tipo 03) se envian como resumen RC con statu=3.",
                    "Si vas a enviar comunicacion de baja RA, todos los detalles deben ser de documentos compatibles con RA."
                }
            });
        }

        if (modoEnvio == ModoEnvioBaja.ResumenBoletas)
        {
            return await EnviarResumenBoletas(requestBaja, cancellationToken);
        }

        var errorConfiguracionBaja = await AplicarConfiguracionCpeDeCompaniaAsync(requestBaja, cancellationToken);
        if (errorConfiguracionBaja is not null)
        {
            return BadRequest(new { ok = false, mensaje = errorConfiguracionBaja });
        }

        var errores = ValidarRequestBaja(requestBaja);
        if (errores.Count > 0)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Existen campos obligatorios faltantes o inválidos para enviar la baja.",
                errores
            });
        }

        var tipoProceso = ParseTipoProceso(requestBaja.TIPO_PROCESO);
        if (!tipoProceso.HasValue || tipoProceso.Value < 1 || tipoProceso.Value > 3)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "TIPO_PROCESO inválido.",
                errores = new[] { "TIPO_PROCESO debe ser 1 (producción), 2 (homologación) o 3 (beta)." }
            });
        }

        try
        {
            var rutaPfxNormalizada = ResolverRutaPfx(requestBaja.RUTA_PFX ?? string.Empty);
            var errorCertificado = CrearRespuestaCertificadoInvalidoSiCorresponde(requestBaja.RUTA_PFX, rutaPfxNormalizada);
            if (errorCertificado is not null)
            {
                return Ok(NormalizarRespuestaResumen(errorCertificado));
            }

            var baja = MapearBajaLegacy(requestBaja, tipoProceso.Value, rutaPfxNormalizada);
            var respuestaLegacy = ObtenerRespuestaLegacyForzadaSiCorresponde("resumen/enviar-baja")
                ?? _cpeGateway.EnvioBaja(baja);
            var flgRta = ObtenerValorLegacy(respuestaLegacy, "flg_rta", "0");
            var codSunat = ObtenerValorLegacy(respuestaLegacy, "cod_sunat");
            var envioOk = string.Equals(flgRta, "1", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(codSunat);

            var registroBd = envioOk
                ? await RegistrarResumenEnBaseDatosAsync(requestBaja, respuestaLegacy, cancellationToken)
                : null;

            return Ok(NormalizarRespuestaResumen(respuestaLegacy, registroBd: registroBd));
        }
        catch (Exception ex)
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, NormalizarRespuestaResumen(
                null,
                $"Error al enviar baja: {ex.Message}"));
        }
    }

    [AllowAnonymous]
    [HttpPost("resumen/enviar", Name = "EnviarResumenBoletas")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    [ProducesResponseType((int)HttpStatusCode.InternalServerError)]
    public async Task<IActionResult> EnviarResumenBoletas([FromBody] EnviarResumenBoletasRequest? request, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Payload requerido.",
                errores = new[] { "El body del request es obligatorio." }
            });
        }

        if (TryAplicarErrorForzadoResumen("resumen/enviar", out var respuestaForzadaResumen))
        {
            return respuestaForzadaResumen!;
        }

        var errorConfiguracion = await AplicarConfiguracionCpeDeCompaniaAsync(request, cancellationToken);
        if (errorConfiguracion is not null)
        {
            return BadRequest(new { ok = false, mensaje = errorConfiguracion });
        }

        var errores = ValidarRequestResumen(request);
        if (errores.Count > 0)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Existen campos obligatorios faltantes o inválidos.",
                errores
            });
        }

        var tipoProceso = ParseTipoProceso(request.TIPO_PROCESO);
        if (!tipoProceso.HasValue || tipoProceso.Value < 1 || tipoProceso.Value > 3)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "TIPO_PROCESO inválido.",
                errores = new[] { "TIPO_PROCESO debe ser 1 (producción), 2 (homologación) o 3 (beta)." }
            });
        }

        try
        {
            var errorIntegridad = await ValidarCompletitudResumenBoletasAsync(request, cancellationToken);
            if (errorIntegridad is not null)
            {
                return Conflict(new { ok = false, mensaje = errorIntegridad });
            }

            var rutaPfxNormalizada = ResolverRutaPfx(request.RUTA_PFX ?? string.Empty);
            var errorCertificado = CrearRespuestaCertificadoInvalidoSiCorresponde(request.RUTA_PFX, rutaPfxNormalizada);
            if (errorCertificado is not null)
            {
                return Ok(NormalizarRespuestaResumen(errorCertificado));
            }

            var resumen = MapearResumenLegacy(request, tipoProceso.Value, rutaPfxNormalizada);
            var respuestaLegacy = ObtenerRespuestaLegacyForzadaSiCorresponde("resumen/enviar")
                ?? _cpeGateway.EnvioResumen(resumen);
            var flgRta = ObtenerValorLegacy(respuestaLegacy, "flg_rta", "0");
            var codSunat = ObtenerValorLegacy(respuestaLegacy, "cod_sunat");
            var envioOk = string.Equals(flgRta, "1", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(codSunat);

            var registroBd = envioOk
                ? await RegistrarResumenEnBaseDatosAsync(request, respuestaLegacy, cancellationToken)
                : null;

            return Ok(NormalizarRespuestaResumen(respuestaLegacy, registroBd: registroBd));
        }
        catch (Exception ex)
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, NormalizarRespuestaResumen(
                null,
                $"Error al enviar resumen: {ex.Message}"));
        }
    }

    [AllowAnonymous]
    [HttpPost("resumen/consultar", Name = "ConsultarResumenTicket")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    [ProducesResponseType((int)HttpStatusCode.InternalServerError)]
    public async Task<IActionResult> ConsultarResumenTicket([FromBody] ConsultarResumenTicketRequest? request, CancellationToken cancellationToken)
    {
        return await ConsultarResumenTicketCore(request, cancellationToken);
    }

    [AllowAnonymous]
    [HttpPost("resumen/consultar-baja", Name = "ConsultarResumenBajaTicket")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    [ProducesResponseType((int)HttpStatusCode.InternalServerError)]
    public async Task<IActionResult> ConsultarResumenBajaTicket([FromBody] ConsultarResumenTicketRequest? request, CancellationToken cancellationToken)
    {
        return await ConsultarResumenTicketCore(request, cancellationToken, "RC");
    }

    private async Task<IActionResult> ConsultarResumenTicketCore(
        ConsultarResumenTicketRequest? request,
        CancellationToken cancellationToken,
        string? tipoDocumentoForzado = null)
    {
        if (request is null)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Payload requerido."
            });
        }

        if (!request.RESUMEN_ID.HasValue || request.RESUMEN_ID.Value <= 0)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "RESUMEN_ID es requerido y debe ser mayor a 0."
            });
        }

        var resumenIdLong = request.RESUMEN_ID.Value;
        var resumenId = resumenIdLong.ToString(CultureInfo.InvariantCulture);
        var ticket = (request.TICKET ?? string.Empty).Trim();
        var codigoSunatActual = (request.CODIGO_SUNAT ?? string.Empty).Trim();
        var mensajeSunatActual = (request.MENSAJE_SUNAT ?? string.Empty).Trim();
        if (!EsTicketNumerico(ticket) && string.IsNullOrWhiteSpace(mensajeSunatActual))
        {
            return Ok(new
            {
                ok = false,
                accion = "error",
                mensaje = "No se generó un ticket de SUNAT. Intente enviar el resumen nuevamente.",
                cdr_base64 = string.Empty
            });
        }

        if (EsCodigoSunatConErrorSoap(codigoSunatActual) || string.Equals(codigoSunatActual, "0109", StringComparison.OrdinalIgnoreCase))
        {
            codigoSunatActual = string.Empty;
            mensajeSunatActual = string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(codigoSunatActual))
        {
            var cdrBase64Guardado = await _mediator.ObtenerCdrBase64ResumenAsync(resumenIdLong, cancellationToken);
            return Ok(new
            {
                ok = true,
                accion = "ya_consultado",
                mensaje = "El numero de ticket que selecciono ya fue consultado correctamente",
                cod_sunat = codigoSunatActual,
                msj_sunat = mensajeSunatActual,
                cdr_recibido = !string.IsNullOrWhiteSpace(cdrBase64Guardado),
                cdr_base64 = cdrBase64Guardado ?? string.Empty
            });
        }

        if (!EsTicketNumerico(ticket))
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "TICKET inválido. Debe ser numérico."
            });
        }

        var errorConfiguracion = await AplicarConfiguracionCpeDeCompaniaAsync(request, cancellationToken);
        if (errorConfiguracion is not null)
        {
            return BadRequest(new { ok = false, mensaje = errorConfiguracion });
        }

        if (string.IsNullOrWhiteSpace(request.RUC) ||
            string.IsNullOrWhiteSpace(request.USUARIO_SOL_EMPRESA) ||
            string.IsNullOrWhiteSpace(request.PASS_SOL_EMPRESA) ||
            string.IsNullOrWhiteSpace(request.SECUENCIA))
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "RUC, USUARIO_SOL_EMPRESA, PASS_SOL_EMPRESA y SECUENCIA son requeridos para consultar."
            });
        }

        var tipoProceso = ParseTipoProceso(request.TIPO_PROCESO) ?? TipoProcesoPruebas;
        if (tipoProceso < 1 || tipoProceso > 3)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "TIPO_PROCESO inválido. Debe ser 1, 2 o 3."
            });
        }

        Dictionary<string, string> respuestaSunat;
        try
        {
            var tipoDocumentoConsulta = string.IsNullOrWhiteSpace(tipoDocumentoForzado)
                ? (string.IsNullOrWhiteSpace(request.TIPO_DOCUMENTO) ? "RC" : request.TIPO_DOCUMENTO.Trim())
                : tipoDocumentoForzado.Trim();

            var consultaTicket = new CONSULTA_TICKET
            {
                TIPO_PROCESO = tipoProceso,
                NRO_DOCUMENTO_EMPRESA = request.RUC.Trim(),
                USUARIO_SOL_EMPRESA = request.USUARIO_SOL_EMPRESA.Trim(),
                PASS_SOL_EMPRESA = request.PASS_SOL_EMPRESA.Trim(),
                TICKET = ticket,
                TIPO_DOCUMENTO = tipoDocumentoConsulta,
                NRO_DOCUMENTO = request.SECUENCIA.Trim()
            };

            respuestaSunat = _cpeGateway.ConsultaTicket(consultaTicket);
        }
        catch (Exception ex)
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, new
            {
                ok = false,
                accion = "consulta_sunat_error",
                mensaje = $"Error al consultar SUNAT: {ex.Message}",
                cdr_base64 = string.Empty
            });
        }

        var codSunat = ObtenerValorLegacy(respuestaSunat, "cod_sunat");
        var msjSunat = ObtenerValorLegacy(respuestaSunat, "msj_sunat");
        var hashCpe = ObtenerValorLegacy(respuestaSunat, "hash_cpe");
        var hashCdr = ObtenerValorLegacy(respuestaSunat, "hash_cdr");
        var cdrBase64 = ObtenerValorLegacy(respuestaSunat, "cdr_base64");

        if (EsCodigoSunatConErrorSoap(codSunat) || string.IsNullOrWhiteSpace(codSunat))
        {
            return Ok(new
            {
                ok = false,
                accion = "error",
                mensaje = string.IsNullOrWhiteSpace(msjSunat)
                    ? "SUNAT no devolvió una respuesta válida para el ticket. Intente nuevamente."
                    : msjSunat,
                cod_sunat = codSunat,
                msj_sunat = msjSunat,
                cdr_recibido = false,
                cdr_base64 = string.Empty
            });
        }

        var codSunatDb = SanitizarCampoListaOrden(codSunat);
        var msjSunatDb = SanitizarCampoListaOrden(msjSunat);
        var hashCdrDb = SanitizarCampoListaOrden(hashCdr);
        var cdrBase64Db = LimpiarBase64(cdrBase64);

        var dataEdicion = $"{resumenId}|{codSunatDb}|{msjSunatDb}|{hashCdrDb}|{cdrBase64Db}";
        var actualizacionResumen = await _mediator.EditarResumenBoletasAsync(dataEdicion, cancellationToken);
        if (string.IsNullOrWhiteSpace(actualizacionResumen))
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, new
            {
                ok = false,
                accion = "actualizar_resumen_error",
                mensaje = "No se pudo actualizar el resumen con uspEditarRBweb.",
                cod_sunat = codSunat,
                msj_sunat = msjSunat,
                hash_cdr = hashCdr,
                cdr_recibido = !string.IsNullOrWhiteSpace(cdrBase64Db),
                cdr_base64 = cdrBase64Db
            });
        }

        var documentosActualizados = await _mediator.ActualizarRespuestaSunatDocumentoVentaPorResumenAsync(
            resumenIdLong,
            codSunatDb,
            msjSunatDb,
            hashCdrDb,
            cancellationToken);

        if (documentosActualizados <= 0)
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, new
            {
                ok = false,
                accion = "actualizar_documentoventa_error",
                mensaje = "No se pudo actualizar CodigoSunat/MensajeSunat en DocumentoVenta para el lote consultado.",
                cod_sunat = codSunat,
                msj_sunat = msjSunat,
                hash_cdr = hashCdr,
                cdr_recibido = !string.IsNullOrWhiteSpace(cdrBase64Db),
                cdr_base64 = cdrBase64Db
            });
        }

        var cdrBase64GuardadoBd = await _mediator.ObtenerCdrBase64ResumenAsync(resumenIdLong, cancellationToken);
        var cdrBase64Respuesta = string.IsNullOrWhiteSpace(cdrBase64GuardadoBd) ? cdrBase64Db : cdrBase64GuardadoBd;
        var cdrRecibido = !string.IsNullOrWhiteSpace(cdrBase64Respuesta);

        if (CodigosSunatRetornoBoletas.Contains(codSunat))
        {
            var retornoBoletas = await _mediator.RetornarBoletasAsync(resumenId, cancellationToken);
            if (string.IsNullOrWhiteSpace(retornoBoletas))
            {
                return StatusCode((int)HttpStatusCode.InternalServerError, new
                {
                    ok = false,
                    accion = "retornar_boletas_error",
                    mensaje = "No se pudo ejecutar uspRetornarBoletas.",
                    cod_sunat = codSunat,
                    msj_sunat = msjSunat
                });
            }

            return Ok(new
            {
                ok = true,
                accion = "retornar_boletas",
                mensaje = string.IsNullOrWhiteSpace(msjSunat) ? "Se retornaron boletas a pendiente." : msjSunat,
                cod_sunat = codSunat,
                msj_sunat = msjSunat,
                hash_cdr = hashCdr,
                hash_cpe = hashCpe,
                documentos_actualizados = documentosActualizados,
                cdr_recibido = cdrRecibido,
                cdr_base64 = cdrBase64Respuesta,
                requiere_reenvio = true
            });
        }

        return Ok(new
        {
            ok = true,
            accion = "consultado_correctamente",
            mensaje = "Se consulto Correctamente",
            cod_sunat = codSunat,
            msj_sunat = msjSunat,
            hash_cdr = hashCdr,
            hash_cpe = hashCpe,
            documentos_actualizados = documentosActualizados,
            cdr_recibido = cdrRecibido,
            cdr_base64 = cdrBase64Respuesta
        });
    }

    [AllowAnonymous]
    [HttpPost("factura/enviar", Name = "EnviarFacturaElectronica")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    [ProducesResponseType((int)HttpStatusCode.InternalServerError)]
    public async Task<IActionResult> EnviarFacturaElectronica([FromBody] EnviarFacturaRequest? request, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Payload requerido.",
                errores = new[] { "El body del request es obligatorio." }
            });
        }

        if (TryAplicarErrorForzadoEnvioDocumento("factura/enviar", out var respuestaForzadaFactura))
        {
            return respuestaForzadaFactura!;
        }

        var requestFactura = NormalizarRequestFactura(request);
        var errores = ValidarRequestFactura(requestFactura);
        if (errores.Count > 0)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Existen campos obligatorios faltantes o inválidos para enviar la factura.",
                errores
            });
        }

        var tipoProceso = ParseTipoProceso(requestFactura.TIPO_PROCESO);
        if (!tipoProceso.HasValue || tipoProceso.Value < 1 || tipoProceso.Value > 3)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "TIPO_PROCESO inválido.",
                errores = new[] { "TIPO_PROCESO debe ser 1 (producción), 2 (homologación) o 3 (beta)." }
            });
        }

        try
        {
            return Ok(await EjecutarEnvioFacturaAsync(
                requestFactura,
                tipoProceso.Value,
                cancellationToken,
                subirArchivosCpe: true,
                registrarDocumentoVentaSiNoExiste: true));
        }
        catch (Exception ex)
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, NormalizarRespuestaFactura(
                null,
                $"Error al enviar factura: {ex.Message}"));
        }
    }

    [AllowAnonymous]
    [HttpPost("factura-servicio/enviar-ose", Name = "EnviarFacturaServicioOse")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    [ProducesResponseType((int)HttpStatusCode.InternalServerError)]
    public async Task<IActionResult> EnviarFacturaServicioOse([FromBody] EnviarFacturaRequest? request, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Payload requerido.",
                errores = new[] { "El body del request es obligatorio." }
            });
        }

        if (TryAplicarErrorForzadoEnvioDocumento("factura-servicio/enviar-ose", out var respuestaForzadaFactura))
        {
            return respuestaForzadaFactura!;
        }

        NormalizarFacturaServicioOse(request);
        var requestFactura = NormalizarRequestFactura(request);
        var errores = ValidarRequestFacturaServicioOse(requestFactura);
        if (errores.Count > 0)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Existen campos obligatorios faltantes o inválidos para enviar la factura de servicio al OSE.",
                errores
            });
        }

        var tipoProceso = ParseTipoProceso(requestFactura.TIPO_PROCESO);
        if (!tipoProceso.HasValue || tipoProceso.Value < 1 || tipoProceso.Value > 3)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "TIPO_PROCESO inválido.",
                errores = new[] { "TIPO_PROCESO debe ser 1 (producción), 2 (homologación) o 3 (beta)." }
            });
        }

        try
        {
            return Ok(await EjecutarEnvioFacturaAsync(
                requestFactura,
                tipoProceso.Value,
                cancellationToken,
                subirArchivosCpe: true,
                registrarDocumentoVentaSiNoExiste: true));
        }
        catch (Exception ex)
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, NormalizarRespuestaFactura(
                null,
                $"Error al enviar factura de servicio al OSE: {ex.Message}"));
        }
    }

    [AllowAnonymous]
    [HttpPost("factura-servicio/registrar-bd", Name = "RegistrarFacturaServicioAceptadaEnBd")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    public async Task<IActionResult> RegistrarFacturaServicioAceptadaEnBd([FromBody] EnviarFacturaRequest? request, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Payload requerido.",
                errores = new[] { "El body del request es obligatorio." }
            });
        }

        var codSunat = (request.COD_SUNAT ?? string.Empty).Trim();
        if (!EsCodigoFacturaAceptado(codSunat))
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Solo se puede registrar en BD una factura aceptada.",
                errores = new[] { "COD_SUNAT debe ser '0'." }
            });
        }

        if (string.IsNullOrWhiteSpace(request.NRO_COMPROBANTE))
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "NRO_COMPROBANTE es requerido para registrar en BD."
            });
        }

        NormalizarFacturaServicioOse(request);
        var requestFactura = NormalizarRequestFactura(request);
        var registroBd = await RegistrarFacturaServicioDirectaEnBaseDatosAsync(
            requestFactura,
            codSunat,
            request.MSJ_SUNAT,
            request.HASH_CPE,
            cancellationToken);

        return Ok(registroBd);
    }

    [AllowAnonymous]
    [HttpGet("factura-servicio/correlativo", Name = "GetCorrelativoFacturaServicio")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    public async Task<IActionResult> ObtenerCorrelativoFacturaServicio(
        [FromQuery] int companiaId,
        [FromQuery] string? serie = null,
        CancellationToken cancellationToken = default)
    {
        if (companiaId <= 0)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "companiaId es requerido."
            });
        }

        var correlativo = await ObtenerSerieNumeroFacturaServicioAsync(companiaId, serie, cancellationToken);
        if (string.IsNullOrWhiteSpace(correlativo.Serie) || string.IsNullOrWhiteSpace(correlativo.Numero))
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "No se pudo generar el correlativo de factura de servicio. Verifique la serie de factura."
            });
        }

        return Ok(new
        {
            ok = true,
            companiaId,
            serie = correlativo.Serie,
            ultimoNumero = correlativo.UltimoNumero,
            numero = correlativo.Numero,
            nroComprobante = $"{correlativo.Serie}-{correlativo.Numero}"
        });
    }

    [Authorize]
    [HttpGet("correlativo", Name = "GetCorrelativoNota")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> ObtenerCorrelativoNota(
        [FromQuery] int companiaId,
        [FromQuery] string? serie = null,
        [FromQuery] string? maquina = null,
        [FromQuery] string? documento = null,
        CancellationToken cancellationToken = default)
    {
        var documentoLimpio = (documento ?? string.Empty).Trim().ToUpperInvariant();
        var requiereSerieMaquina = RequiereSerieMaquina(documentoLimpio);
        var serieLimpia = (serie ?? string.Empty).Trim().ToUpperInvariant();

        if (companiaId <= 0)
            return BadRequest(new { ok = false, mensaje = "companiaId es requerido." });

        if (requiereSerieMaquina)
        {
            var maquinaLimpia = (maquina ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(maquinaLimpia))
                return BadRequest(new { ok = false, mensaje = "maquina es requerida para BOLETA o FACTURA." });

            serieLimpia = await ObtenerSerieMaquinaAsync(maquinaLimpia, documentoLimpio, cancellationToken);
            if (string.IsNullOrWhiteSpace(serieLimpia))
            {
                return NotFound(new
                {
                    ok = false,
                    mensaje = $"La máquina {maquinaLimpia} no tiene una serie de {documentoLimpio.ToLowerInvariant()} configurada."
                });
            }
        }
        else if (string.IsNullOrWhiteSpace(serieLimpia))
        {
            return BadRequest(new { ok = false, mensaje = "serie es requerida." });
        }

        await using var con = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
        await using var cmd = new SqlCommand("""
            WITH Numeros AS (
                SELECT CASE
                    WHEN LTRIM(RTRIM(ISNULL(DocuNumero, ''))) <> ''
                     AND LTRIM(RTRIM(ISNULL(DocuNumero, ''))) NOT LIKE '%[^0-9]%'
                    THEN CONVERT(int, LTRIM(RTRIM(DocuNumero)))
                    ELSE 0
                END AS Numero
                FROM DocumentoVenta
                WHERE CompaniaId = @CompaniaId
                  AND LTRIM(RTRIM(ISNULL(DocuSerie, ''))) = @Serie
                  AND (@Documento = '' OR UPPER(LTRIM(RTRIM(ISNULL(DocuDocumento, '')))) = @Documento)
            )
            SELECT
                RIGHT('00000000' + CONVERT(varchar(8), ISNULL(MAX(Numero), 0)), 8) AS UltimoNumero,
                RIGHT('00000000' + CONVERT(varchar(8), ISNULL(MAX(Numero), 0) + 1), 8) AS Numero
            FROM Numeros;
            """, con);
        cmd.Parameters.AddWithValue("@CompaniaId", companiaId);
        cmd.Parameters.AddWithValue("@Serie", serieLimpia);
        cmd.Parameters.AddWithValue("@Documento", documentoLimpio);
        await con.OpenAsync(cancellationToken);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var ultimoNumero = reader["UltimoNumero"]?.ToString()?.Trim() ?? "00000000";
        var numero = reader["Numero"]?.ToString()?.Trim() ?? "00000001";

        return Ok(new
        {
            ok = true,
            companiaId,
            serie = serieLimpia,
            ultimoNumero,
            numero,
            nroComprobante = $"{serieLimpia}-{numero}"
        });
    }

    [AllowAnonymous]
    [HttpGet("pago-varios", Name = "GetPagoVariosPendientes")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> ListarPagoVariosPendientes(
        [FromQuery] int usuarioId,
        [FromQuery] string? usuario = null,
        CancellationToken cancellationToken = default)
    {
        if (usuarioId <= 0)
            return BadRequest(new { ok = false, mensaje = "usuarioId es requerido." });

        await using var con = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
        await using var cmd = new SqlCommand("usplistarPagoVariosWEB", con)
        {
            CommandType = CommandType.StoredProcedure
        };
        cmd.Parameters.AddWithValue("@UsuarioId", usuarioId);

        await con.OpenAsync(cancellationToken);
        var raw = (await cmd.ExecuteScalarAsync(cancellationToken))?.ToString() ?? string.Empty;
        var items = ParsePagoVariosItems(raw);

        return Ok(new { ok = true, count = items.Count, items });
    }

    [AllowAnonymous]
    [HttpGet("pago-varios/count", Name = "GetPagoVariosPendientesCount")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> ContarPagoVariosPendientes(
        [FromQuery] int usuarioId,
        [FromQuery] string? usuario = null,
        CancellationToken cancellationToken = default)
    {
        if (usuarioId <= 0)
            return Ok(new { ok = true, count = 0 });

        await using var con = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
        await using var cmd = new SqlCommand("usplistarPagoVariosWEB", con)
        {
            CommandType = CommandType.StoredProcedure
        };
        cmd.Parameters.AddWithValue("@UsuarioId", usuarioId);

        await con.OpenAsync(cancellationToken);
        var raw = (await cmd.ExecuteScalarAsync(cancellationToken))?.ToString() ?? string.Empty;
        var items = ParsePagoVariosItems(raw);

        return Ok(new { ok = true, count = items.Count });
    }

    [AllowAnonymous]
    [HttpGet("pago-varios/historial", Name = "GetPagoVariosHistorial")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> ListarPagoVariosHistorial(
        [FromQuery] DateTime? fechaInicio,
        [FromQuery] DateTime? fechaFin,
        CancellationToken cancellationToken = default)
    {
        var inicio = (fechaInicio ?? DateTime.Today).Date;
        var fin = (fechaFin ?? inicio).Date;
        if (fin < inicio)
            return BadRequest(new { ok = false, mensaje = "El rango de fechas no es válido." });

        await using var con = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
        await using var cmd = new SqlCommand("""
            SELECT PagoId, ISNULL(CajaId, 0) AS CajaId,
                   COALESCE(CONVERT(char(10), FehaRegistro, 103) + ' ' + CONVERT(char(8), FehaRegistro, 108),
                            CONVERT(char(10), FechaEmision, 103)) AS FechaEmision,
                   ISNULL(Descripcion, '') AS Descripcion,
                   ISNULL(FormaPago, '') AS FormaPago, ISNULL(Entidad, '') AS Entidad,
                   ISNULL(Efectivo, 0) AS Efectivo, ISNULL(Deposito, 0) AS Deposito,
                   ISNULL(NroOperacion, '') AS NroOperacion, ISNULL(Usuario, '') AS Usuario,
                   ISNULL(PagoTotal, 0) AS Total
              FROM PagoVarios
             WHERE FechaEmision >= @Inicio
               AND FechaEmision < DATEADD(day, 1, @Fin)
             ORDER BY PagoId DESC;
            """, con);
        cmd.Parameters.AddWithValue("@Inicio", inicio);
        cmd.Parameters.AddWithValue("@Fin", fin);

        await con.OpenAsync(cancellationToken);
        var items = new List<PagoVariosHistorialItemResponse>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new PagoVariosHistorialItemResponse
            {
                PagoId = Convert.ToInt64(reader["PagoId"], CultureInfo.InvariantCulture),
                CajaId = Convert.ToInt64(reader["CajaId"], CultureInfo.InvariantCulture),
                FechaEmision = reader["FechaEmision"]?.ToString() ?? string.Empty,
                Descripcion = reader["Descripcion"]?.ToString() ?? string.Empty,
                FormaPago = reader["FormaPago"]?.ToString() ?? string.Empty,
                Entidad = reader["Entidad"]?.ToString() ?? string.Empty,
                Efectivo = Convert.ToDecimal(reader["Efectivo"], CultureInfo.InvariantCulture),
                Deposito = Convert.ToDecimal(reader["Deposito"], CultureInfo.InvariantCulture),
                NroOperacion = reader["NroOperacion"]?.ToString() ?? string.Empty,
                Usuario = reader["Usuario"]?.ToString() ?? string.Empty,
                Total = Convert.ToDecimal(reader["Total"], CultureInfo.InvariantCulture)
            });
        }

        return Ok(new { ok = true, items });
    }

    [AllowAnonymous]
    [HttpGet("pago-varios/{pagoId:long}", Name = "GetPagoVariosDetalle")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.NotFound)]
    public async Task<IActionResult> ObtenerPagoVariosDetalle(
        long pagoId,
        CancellationToken cancellationToken = default)
    {
        if (pagoId <= 0)
            return BadRequest(new { ok = false, mensaje = "Pago Varios inválido." });

        await using var con = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
        await con.OpenAsync(cancellationToken);

        PagoVariosHistorialItemResponse? pago = null;
        await using (var pagoCmd = new SqlCommand("""
            SELECT PagoId, ISNULL(CajaId, 0) AS CajaId,
                   COALESCE(CONVERT(char(10), FehaRegistro, 103) + ' ' + CONVERT(char(8), FehaRegistro, 108),
                            CONVERT(char(10), FechaEmision, 103)) AS FechaEmision,
                   ISNULL(Descripcion, '') AS Descripcion,
                   ISNULL(FormaPago, '') AS FormaPago, ISNULL(Entidad, '') AS Entidad,
                   ISNULL(Efectivo, 0) AS Efectivo, ISNULL(Deposito, 0) AS Deposito,
                   ISNULL(NroOperacion, '') AS NroOperacion, ISNULL(Usuario, '') AS Usuario,
                   ISNULL(PagoTotal, 0) AS Total
              FROM PagoVarios
             WHERE PagoId = @PagoId;
            """, con))
        {
            pagoCmd.Parameters.AddWithValue("@PagoId", pagoId);
            await using var reader = await pagoCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                pago = new PagoVariosHistorialItemResponse
                {
                    PagoId = Convert.ToInt64(reader["PagoId"], CultureInfo.InvariantCulture),
                    CajaId = Convert.ToInt64(reader["CajaId"], CultureInfo.InvariantCulture),
                    FechaEmision = reader["FechaEmision"]?.ToString() ?? string.Empty,
                    Descripcion = reader["Descripcion"]?.ToString() ?? string.Empty,
                    FormaPago = reader["FormaPago"]?.ToString() ?? string.Empty,
                    Entidad = reader["Entidad"]?.ToString() ?? string.Empty,
                    Efectivo = Convert.ToDecimal(reader["Efectivo"], CultureInfo.InvariantCulture),
                    Deposito = Convert.ToDecimal(reader["Deposito"], CultureInfo.InvariantCulture),
                    NroOperacion = reader["NroOperacion"]?.ToString() ?? string.Empty,
                    Usuario = reader["Usuario"]?.ToString() ?? string.Empty,
                    Total = Convert.ToDecimal(reader["Total"], CultureInfo.InvariantCulture)
                };
            }
        }

        if (pago is null)
            return NotFound(new { ok = false, mensaje = "No se encontró el pago realizado." });

        var items = new List<PagoVariosDetalleItemResponse>();
        await using (var detalleCmd = new SqlCommand("""
            SELECT dp.DocuId, dp.NotaId, ISNULL(d.DocuSerie, '') AS Serie,
                   ISNULL(d.DocuNumero, '') AS Numero, ISNULL(c.ClienteCodigo, '') AS Codigo,
                   ISNULL(c.ClienteRazon, '') AS RazonSocial, ISNULL(dp.Monto, 0) AS Monto,
                   ISNULL(dp.ConceptoOBS, '') AS ConceptoOBS, ISNULL(dp.Efectivo, 0) AS Efectivo,
                   ISNULL(dp.Deposito, 0) AS Deposito
              FROM DetallePVarios dp
              LEFT JOIN DocumentoVenta d ON d.DocuId = dp.DocuId
              LEFT JOIN NotaPedido n ON n.NotaId = dp.NotaId
              LEFT JOIN Cliente c ON c.ClienteId = n.ClienteId
             WHERE dp.PagoId = @PagoId
             ORDER BY dp.NotaId;
            """, con))
        {
            detalleCmd.Parameters.AddWithValue("@PagoId", pagoId);
            await using var reader = await detalleCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var serie = reader["Serie"]?.ToString()?.Trim() ?? string.Empty;
                var numero = reader["Numero"]?.ToString()?.Trim() ?? string.Empty;
                items.Add(new PagoVariosDetalleItemResponse
                {
                    DocuId = Convert.ToInt64(reader["DocuId"], CultureInfo.InvariantCulture),
                    NotaId = Convert.ToInt64(reader["NotaId"], CultureInfo.InvariantCulture),
                    Documento = string.Join("-", new[] { serie, numero }.Where(x => x.Length > 0)),
                    Codigo = reader["Codigo"]?.ToString()?.Trim() ?? string.Empty,
                    RazonSocial = reader["RazonSocial"]?.ToString()?.Trim() ?? string.Empty,
                    Monto = Convert.ToDecimal(reader["Monto"], CultureInfo.InvariantCulture),
                    ConceptoOBS = reader["ConceptoOBS"]?.ToString()?.Trim() ?? string.Empty,
                    Efectivo = Convert.ToDecimal(reader["Efectivo"], CultureInfo.InvariantCulture),
                    Deposito = Convert.ToDecimal(reader["Deposito"], CultureInfo.InvariantCulture)
                });
            }
        }

        return Ok(new { ok = true, pago, items });
    }

    [AllowAnonymous]
    [HttpDelete("pago-varios/{pagoId:long}", Name = "DeletePagoVarios")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> EliminarPagoVarios(
        long pagoId,
        [FromBody] EliminarPagoVariosRequest request,
        CancellationToken cancellationToken = default)
    {
        if (pagoId <= 0)
            return BadRequest(new { ok = false, mensaje = "Pago Varios inválido." });

        var clave = (request?.Clave ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(clave))
            return BadRequest(new { ok = false, mensaje = "Ingrese la clave de administrador." });

        await using var con = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
        await con.OpenAsync(cancellationToken);

        await using (var validarClave = new SqlCommand("""
            SELECT TOP (1) 1
              FROM Usuarios
             WHERE dbo.desincrectar(UsuarioClave) = @Clave
               AND Administrador = 1;
            """, con))
        {
            validarClave.Parameters.AddWithValue("@Clave", clave);
            if (await validarClave.ExecuteScalarAsync(cancellationToken) is null)
                return Unauthorized(new { ok = false, mensaje = "Clave de administrador inválida." });
        }

        var detalles = new List<(long DocuId, long NotaId)>();
        await using (var listarDetalles = new SqlCommand("""
            SELECT DocuId, NotaId
              FROM DetallePVarios
             WHERE PagoId = @PagoId
             ORDER BY PagoId;
            """, con))
        {
            listarDetalles.Parameters.AddWithValue("@PagoId", pagoId);
            await using var reader = await listarDetalles.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                detalles.Add((
                    Convert.ToInt64(reader["DocuId"], CultureInfo.InvariantCulture),
                    Convert.ToInt64(reader["NotaId"], CultureInfo.InvariantCulture)
                ));
            }
        }

        if (detalles.Count == 0)
            return NotFound(new { ok = false, mensaje = "No se encontró el pago realizado." });

        var listaOrden = $"{pagoId}[{string.Join(";", detalles.Select(x => $"{x.DocuId}|{x.NotaId}"))}";
        await using var eliminar = new SqlCommand("uspEliminarPagoVWEB", con)
        {
            CommandType = CommandType.StoredProcedure
        };
        eliminar.Parameters.Add("@ListaOrden", SqlDbType.VarChar, -1).Value = listaOrden;
        var resultado = (await eliminar.ExecuteScalarAsync(cancellationToken))?.ToString()?.Trim();

        if (!string.Equals(resultado, "true", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { ok = false, mensaje = "No se pudo eliminar el pago realizado." });

        return Ok(new { ok = true, mensaje = "Pago realizado eliminado." });
    }

    [AllowAnonymous]
    [HttpPost("pago-varios", Name = "RegisterPagoVarios")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> RegistrarPagoVarios(
        [FromBody] RegistrarPagoVariosRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || request.UsuarioId <= 0)
            return BadRequest(new { ok = false, mensaje = "usuarioId es requerido." });
        if (request.Detalles is null || request.Detalles.Count == 0)
            return BadRequest(new { ok = false, mensaje = "Seleccione documentos para pagar." });

        var concepto = (request.ConceptoOBS ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(concepto))
            concepto = (request.Detalles[0].ConceptoOBS ?? string.Empty).Trim().ToUpperInvariant();
        if (request.Detalles.Any(x => !string.Equals((x.ConceptoOBS ?? string.Empty).Trim(), concepto, StringComparison.OrdinalIgnoreCase)))
            return BadRequest(new { ok = false, mensaje = "Seleccione documentos con el mismo concepto OBS." });

        var total = request.Detalles.Sum(x => x.Monto);
        var formaPago = (request.FormaPago ?? "EFECTIVO").Trim().ToUpperInvariant();
        var entidad = formaPago is "YAPE" or "YAPE/EFECTIVO" or "TARJETA"
            ? "BCP"
            : (request.Entidad ?? "-").Trim();
        var efectivo = formaPago == "EFECTIVO" ? total : Math.Max(0, request.Efectivo);
        var deposito = formaPago == "EFECTIVO" ? 0 : Math.Max(0, request.Deposito);
        if (formaPago != "EFECTIVO" && deposito <= 0)
            deposito = total - efectivo;
        if (Math.Round(efectivo + deposito, 2) != Math.Round(total, 2))
            return BadRequest(new { ok = false, mensaje = "Efectivo + deposito debe cuadrar con el total." });

        var header = string.Join("|", new[]
        {
            "0",
            DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            formaPago,
            entidad,
            efectivo.ToString("0.00", CultureInfo.InvariantCulture),
            deposito.ToString("0.00", CultureInfo.InvariantCulture),
            (request.NroOperacion ?? string.Empty).Trim(),
            (request.Descripcion ?? "PAGO VARIOS").Trim().ToUpperInvariant(),
            (request.Usuario ?? "USUARIO").Trim(),
            request.UsuarioId.ToString(CultureInfo.InvariantCulture),
            concepto,
            total.ToString("0.00", CultureInfo.InvariantCulture),
            (request.Image ?? string.Empty).Trim()
        });

        var efectivoPendiente = efectivo;
        var depositoPendiente = deposito;
        var detalles = string.Join(";", request.Detalles.Select(d =>
        {
            var monto = d.Monto;
            var efectivoDetalle = Math.Min(monto, efectivoPendiente);
            var depositoDetalle = monto - efectivoDetalle;
            efectivoPendiente -= efectivoDetalle;
            depositoPendiente -= depositoDetalle;
            if (depositoPendiente < 0) depositoPendiente = 0;
            return string.Join("|", new[]
            {
                d.DocuId.ToString(CultureInfo.InvariantCulture),
                d.NotaId.ToString(CultureInfo.InvariantCulture),
                monto.ToString("0.00", CultureInfo.InvariantCulture),
                concepto,
                efectivoDetalle.ToString("0.00", CultureInfo.InvariantCulture),
                depositoDetalle.ToString("0.00", CultureInfo.InvariantCulture)
            });
        }));

        await using var con = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
        await using var cmd = new SqlCommand("uspInsertarPagoVariosWEB", con)
        {
            CommandType = CommandType.StoredProcedure
        };
        cmd.Parameters.AddWithValue("@ListaOrden", $"{header}[{detalles};");

        await con.OpenAsync(cancellationToken);
        var raw = (await cmd.ExecuteScalarAsync(cancellationToken))?.ToString()?.Trim() ?? string.Empty;
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))
        {
            await CerrarSaldosPagoVariosAsync(con, null, request.Detalles, cancellationToken);
            return Ok(new { ok = true, resultado = raw });
        }
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new
            {
                ok = false,
                codigo = "CAJA_CHICA_CERRADA",
                resultado = raw,
                mensaje = "No se aperturó caja chica. Favor de abrir una nueva caja."
            });
        }
        if (string.Equals(raw, "OPERACION", StringComparison.OrdinalIgnoreCase))
            return BadRequest(new { ok = false, codigo = "OPERACION", resultado = raw, mensaje = "El numero de operacion ya existe." });

        return Ok(new { ok = false, resultado = raw, mensaje = raw });
    }

    private static async Task CerrarSaldosPagoVariosAsync(
        SqlConnection con,
        SqlTransaction? tx,
        IEnumerable<RegistrarPagoVariosDetalleRequest> detalles,
        CancellationToken cancellationToken)
    {
        foreach (var detalle in detalles)
        {
            await using var cmd = tx is null
                ? new SqlCommand("""
                    UPDATE NotaPedido
                       SET NotaAcuenta = CASE
                               WHEN ISNULL(NotaTotal, 0) > 0
                                AND ISNULL(NotaAcuenta, 0) + @Monto > ISNULL(NotaTotal, 0)
                               THEN NotaTotal
                               ELSE ISNULL(NotaAcuenta, 0) + @Monto
                           END,
                           NotaSaldo = 0
                     WHERE NotaId = @NotaId;

                    UPDATE DocumentoVenta
                       SET DocuSaldo = 0
                     WHERE DocuId = @DocuId;
                    """, con)
                : new SqlCommand("""
                    UPDATE NotaPedido
                       SET NotaAcuenta = CASE
                               WHEN ISNULL(NotaTotal, 0) > 0
                                AND ISNULL(NotaAcuenta, 0) + @Monto > ISNULL(NotaTotal, 0)
                               THEN NotaTotal
                               ELSE ISNULL(NotaAcuenta, 0) + @Monto
                           END,
                           NotaSaldo = 0
                     WHERE NotaId = @NotaId;

                    UPDATE DocumentoVenta
                       SET DocuSaldo = 0
                     WHERE DocuId = @DocuId;
                    """, con, tx);

            cmd.Parameters.AddWithValue("@NotaId", detalle.NotaId);
            cmd.Parameters.AddWithValue("@DocuId", detalle.DocuId);
            cmd.Parameters.AddWithValue("@Monto", detalle.Monto);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task<long> RegistrarPagoVariosSinCajaAsync(
        SqlConnection con,
        RegistrarPagoVariosRequest request,
        string concepto,
        string formaPago,
        decimal efectivo,
        decimal deposito,
        decimal total,
        CancellationToken cancellationToken)
    {
        await using var tx = await con.BeginTransactionAsync(cancellationToken);
        try
        {
            await using var insertPago = new SqlCommand("""
                INSERT INTO PagoVarios
                    (CajaId, FechaEmision, FormaPago, Entidad, Efectivo, Deposito,
                     NroOperacion, Descripcion, Usuario, FehaRegistro, PagoTotal)
                VALUES
                    (NULL, CONVERT(date, GETDATE()), @FormaPago, @Entidad, @Efectivo, @Deposito,
                     @NroOperacion, @Descripcion, @Usuario, GETDATE(), @PagoTotal);
                SELECT CONVERT(bigint, SCOPE_IDENTITY());
                """, con, (SqlTransaction)tx);
            insertPago.Parameters.AddWithValue("@FormaPago", formaPago);
            insertPago.Parameters.AddWithValue("@Entidad", (request.Entidad ?? "-").Trim());
            insertPago.Parameters.AddWithValue("@Efectivo", efectivo);
            insertPago.Parameters.AddWithValue("@Deposito", deposito);
            insertPago.Parameters.AddWithValue("@NroOperacion", (request.NroOperacion ?? string.Empty).Trim());
            insertPago.Parameters.AddWithValue("@Descripcion", (request.Descripcion ?? "PAGO VARIOS").Trim());
            insertPago.Parameters.AddWithValue("@Usuario", (request.Usuario ?? "USUARIO").Trim());
            insertPago.Parameters.AddWithValue("@PagoTotal", total);

            var pagoId = Convert.ToInt64(await insertPago.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
            var efectivoPendiente = efectivo;

            foreach (var detalle in request.Detalles)
            {
                var monto = detalle.Monto;
                var efectivoDetalle = Math.Min(monto, efectivoPendiente);
                var depositoDetalle = monto - efectivoDetalle;
                efectivoPendiente -= efectivoDetalle;

                await using var cmd = new SqlCommand("""
                    INSERT INTO DetallePVarios
                        (PagoId, DocuId, NotaId, Monto, ConceptoOBS, Efectivo, Deposito)
                    VALUES
                        (@PagoId, @DocuId, @NotaId, @Monto, @ConceptoOBS, @EfectivoD, @DepositoD);

                    UPDATE NotaPedido
                       SET Efectivo = @EfectivoD,
                           Deposito = @DepositoD,
                           NotaEstado = 'CANCELADO',
                           NotaFormaPago = @FormaPago,
                           EntidadBancaria = @Entidad,
                           NroOperacion = @NroOperacion,
                           NotaAcuenta = CASE
                               WHEN ISNULL(NotaTotal, 0) > 0
                                AND ISNULL(NotaAcuenta, 0) + @Monto > ISNULL(NotaTotal, 0)
                               THEN NotaTotal
                               ELSE ISNULL(NotaAcuenta, 0) + @Monto
                           END,
                           NotaSaldo = 0
                      WHERE NotaId = @NotaId;

                    UPDATE DocumentoVenta
                       SET Efectivo = @EfectivoD,
                           Deposito = @DepositoD,
                           FormaPago = @FormaPago,
                           EntidadBancaria = @Entidad,
                           NroOperacion = @NroOperacion,
                           DocuSaldo = 0
                      WHERE DocuId = @DocuId;
                    """, con, (SqlTransaction)tx);
                cmd.Parameters.AddWithValue("@PagoId", pagoId);
                cmd.Parameters.AddWithValue("@DocuId", detalle.DocuId);
                cmd.Parameters.AddWithValue("@NotaId", detalle.NotaId);
                cmd.Parameters.AddWithValue("@Monto", monto);
                cmd.Parameters.AddWithValue("@ConceptoOBS", concepto);
                cmd.Parameters.AddWithValue("@EfectivoD", efectivoDetalle);
                cmd.Parameters.AddWithValue("@DepositoD", depositoDetalle);
                cmd.Parameters.AddWithValue("@FormaPago", formaPago);
                cmd.Parameters.AddWithValue("@Entidad", (request.Entidad ?? "-").Trim());
                cmd.Parameters.AddWithValue("@NroOperacion", (request.NroOperacion ?? string.Empty).Trim());
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            return pagoId;
        }
        catch
        {
            await tx.RollbackAsync(cancellationToken);
            throw;
        }
    }

    [AllowAnonymous]
    [HttpPost("documentos/{docuId:long}/reenviar-ose", Name = "ReenviarDocumentoPendienteOse")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    [ProducesResponseType((int)HttpStatusCode.NotFound)]
    public async Task<IActionResult> ReenviarDocumentoPendienteOse(long docuId, CancellationToken cancellationToken)
    {
        if (docuId <= 0)
        {
            return BadRequest(new { ok = false, mensaje = "DOCU_ID inválido." });
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, new { ok = false, mensaje = "No se encontró la cadena de conexión." });
        }

        long notaId;
        string tipoCodigo;
        string serie;
        string numero;
        string referencia;
        string asociado;

        const string sqlDocumento = """
            SELECT DocuId, ISNULL(NotaId, 0) AS NotaId, ISNULL(TipoCodigo, '') AS TipoCodigo,
                   ISNULL(DocuSerie, '') AS DocuSerie, ISNULL(DocuNumero, '') AS DocuNumero,
                   ISNULL(DocuNroGuia, '') AS DocuNroGuia, ISNULL(DocuAsociado, '') AS DocuAsociado
            FROM DocumentoVenta
            WHERE DocuId = @DocuId
              AND TipoCodigo IN ('01', '07')
              AND LTRIM(RTRIM(ISNULL(EstadoSunat, ''))) = 'PENDIENTE'
              AND LTRIM(RTRIM(ISNULL(DocuEstado, ''))) <> 'ANULADO';
            """;

        await using (var con = new SqlConnection(connectionString))
        await using (var cmd = new SqlCommand(sqlDocumento, con))
        {
            cmd.Parameters.AddWithValue("@DocuId", docuId);
            await con.OpenAsync(cancellationToken);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return NotFound(new { ok = false, mensaje = "No se encontró un documento pendiente de envío a OSE." });
            }

            notaId = Convert.ToInt64(reader["NotaId"], CultureInfo.InvariantCulture);
            tipoCodigo = reader["TipoCodigo"]?.ToString()?.Trim() ?? string.Empty;
            serie = reader["DocuSerie"]?.ToString()?.Trim() ?? string.Empty;
            numero = reader["DocuNumero"]?.ToString()?.Trim() ?? string.Empty;
            referencia = reader["DocuNroGuia"]?.ToString()?.Trim() ?? string.Empty;
            asociado = reader["DocuAsociado"]?.ToString()?.Trim() ?? string.Empty;
        }

        if (notaId <= 0)
        {
            return BadRequest(new { ok = false, mensaje = "El documento pendiente no tiene una nota asociada para reconstruir el envío." });
        }

        var nota = await _mediator.ObtenerPorIdAsync(notaId, cancellationToken);
        if (nota is null)
        {
            return NotFound(new { ok = false, mensaje = "No se encontró la venta asociada al documento pendiente." });
        }

        var detalles = await _mediator.ListarDetalleAsync(notaId, 1, 5000, cancellationToken);
        var request = await ConstruirRequestFacturaDesdeOrdenAsync(
            nota,
            detalles,
            notaId,
            numero,
            cancellationToken);
        if (request is null)
        {
            return BadRequest(new { ok = false, mensaje = "No se pudo reconstruir el documento para reenviarlo a OSE." });
        }

        request.DOCU_ID = docuId;
        request.NRO_COMPROBANTE = $"{serie}-{numero}".Trim('-');

        if (tipoCodigo == "01")
        {
            request.COD_TIPO_DOCUMENTO = "01";
            request = NormalizarRequestFactura(request);
            var errores = ValidarRequestFactura(request);
            if (errores.Count > 0)
            {
                return BadRequest(new { ok = false, mensaje = "Faltan datos para reenviar la factura.", errores });
            }

            var tipoProceso = ParseTipoProceso(request.TIPO_PROCESO);
            if (!tipoProceso.HasValue || tipoProceso.Value < 1 || tipoProceso.Value > 3)
            {
                return BadRequest(new { ok = false, mensaje = "TIPO_PROCESO inválido." });
            }

            return Ok(await EjecutarEnvioFacturaAsync(
                request,
                tipoProceso.Value,
                cancellationToken,
                subirArchivosCpe: true));
        }

        request.COD_TIPO_DOCUMENTO = "07";
        request.NRO_DOCUMENTO_MODIFICA = referencia;
        request.TIPO_COMPROBANTE_MODIFICA = "01";
        request.COD_TIPO_MOTIVO = "01";
        request.DESCRIPCION_MOTIVO = string.IsNullOrWhiteSpace(nota.NotaConcepto)
            ? DocuConceptoNotaCreditoDefault
            : nota.NotaConcepto.Trim();

        if (long.TryParse(asociado, NumberStyles.Integer, CultureInfo.InvariantCulture, out var docuIdOrigen))
        {
            const string sqlOrigen = "SELECT TOP (1) TipoCodigo, DocuSerie, DocuNumero FROM DocumentoVenta WHERE DocuId = @DocuId;";
            await using var con = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand(sqlOrigen, con);
            cmd.Parameters.AddWithValue("@DocuId", docuIdOrigen);
            await con.OpenAsync(cancellationToken);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                request.TIPO_COMPROBANTE_MODIFICA = reader["TipoCodigo"]?.ToString()?.Trim() ?? "01";
                request.NRO_DOCUMENTO_MODIFICA = $"{reader["DocuSerie"]?.ToString()?.Trim()}-{reader["DocuNumero"]?.ToString()?.Trim()}".Trim('-');
            }
        }

        request = NormalizarRequestNotaCredito(request);
        var erroresNotaCredito = ValidarRequestNotaCredito(request);
        if (erroresNotaCredito.Count > 0)
        {
            return BadRequest(new { ok = false, mensaje = "Faltan datos para reenviar la nota de crédito.", errores = erroresNotaCredito });
        }

        var tipoProcesoNotaCredito = ParseTipoProceso(request.TIPO_PROCESO);
        if (!tipoProcesoNotaCredito.HasValue || tipoProcesoNotaCredito.Value < 1 || tipoProcesoNotaCredito.Value > 3)
        {
            return BadRequest(new { ok = false, mensaje = "TIPO_PROCESO inválido." });
        }

        return Ok(await EjecutarEnvioNotaCreditoAsync(request, tipoProcesoNotaCredito.Value, cancellationToken));
    }

    [AllowAnonymous]
    [HttpGet("facturas-servicio", Name = "GetFacturasServicioEmitidas")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> ListarFacturasServicioEmitidas(
        [FromQuery] DateTime? fechaInicio = null,
        [FromQuery] DateTime? fechaFin = null,
        [FromQuery] string? estadoSunat = null,
        [FromQuery] int? companiaId = null,
        [FromQuery] bool soloServicio = true,
        [FromQuery] bool pendientesOse = false,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? buscar = null,
        CancellationToken cancellationToken = default)
    {
        page = page <= 0 ? 1 : page;
        pageSize = pageSize <= 0 ? 50 : Math.Min(pageSize, 200);

        if (fechaFin?.Date == DateTime.MaxValue.Date || (fechaInicio.HasValue && fechaFin.HasValue && fechaInicio.Value.Date > fechaFin.Value.Date))
            return BadRequest(new { ok = false, mensaje = "El rango de fechas no es válido." });

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, new
            {
                ok = false,
                mensaje = "No se encontró la cadena de conexión para listar facturas de servicio."
            });
        }

        var items = new List<object>();
        await using var con = new SqlConnection(connectionString);
        await con.OpenAsync(cancellationToken);
        await using var cmd = new SqlCommand("dbo.uspListarFacturasServicioWeb", con)
        {
            CommandType = CommandType.StoredProcedure,
            CommandTimeout = 15
        };
        cmd.Parameters.Add("@CompaniaId", SqlDbType.Int).Value = (object?)companiaId ?? DBNull.Value;
        cmd.Parameters.Add("@EstadoSunat", SqlDbType.VarChar, 50).Value = string.IsNullOrWhiteSpace(estadoSunat) ? DBNull.Value : estadoSunat.Trim();
        cmd.Parameters.Add("@FechaInicio", SqlDbType.Date).Value = (object?)fechaInicio?.Date ?? DBNull.Value;
        cmd.Parameters.Add("@FechaFin", SqlDbType.Date).Value = (object?)fechaFin?.Date ?? DBNull.Value;
        cmd.Parameters.Add("@SoloServicio", SqlDbType.Bit).Value = soloServicio;
        cmd.Parameters.Add("@PendientesOse", SqlDbType.Bit).Value = pendientesOse;
        cmd.Parameters.Add("@Page", SqlDbType.Int).Value = page;
        cmd.Parameters.Add("@PageSize", SqlDbType.Int).Value = pageSize;
        cmd.Parameters.Add("@Buscar", SqlDbType.NVarChar, 150).Value = string.IsNullOrWhiteSpace(buscar) ? DBNull.Value : buscar.Trim()[..Math.Min(buscar.Trim().Length, 150)];

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var totalRows = 0;
        if (await reader.ReadAsync(cancellationToken))
            totalRows = Convert.ToInt32(reader["TotalRows"], CultureInfo.InvariantCulture);
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var serieDoc = reader["DocuSerie"]?.ToString()?.Trim() ?? string.Empty;
            var numeroDoc = reader["DocuNumero"]?.ToString()?.Trim() ?? string.Empty;
            var docuEstado = reader["DocuEstado"]?.ToString()?.Trim() ?? string.Empty;
            var relacionadoId = reader["DocuRelacionadoId"] == DBNull.Value ? 0L : Convert.ToInt64(reader["DocuRelacionadoId"], CultureInfo.InvariantCulture);
            var relacionadoSerie = reader["DocuRelacionadoSerie"]?.ToString()?.Trim() ?? string.Empty;
            var relacionadoNumero = reader["DocuRelacionadoNumero"]?.ToString()?.Trim() ?? string.Empty;
            var relacionadoNro = string.IsNullOrWhiteSpace(relacionadoSerie) ? relacionadoNumero : $"{relacionadoSerie}-{relacionadoNumero}";
            var tieneRelacionadoAnulacion = relacionadoId > 0 && string.Equals(docuEstado, "ANULADO", StringComparison.OrdinalIgnoreCase);
            items.Add(new
            {
                docuId = reader["DocuId"] == DBNull.Value ? 0L : Convert.ToInt64(reader["DocuId"], CultureInfo.InvariantCulture),
                notaId = reader["NotaId"] == DBNull.Value ? (long?)null : Convert.ToInt64(reader["NotaId"], CultureInfo.InvariantCulture),
                companiaId = reader["CompaniaId"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["CompaniaId"], CultureInfo.InvariantCulture),
                documento = reader["DocuDocumento"]?.ToString()?.Trim() ?? string.Empty,
                docuSerie = serieDoc,
                docuNumero = numeroDoc,
                serie = serieDoc,
                numero = numeroDoc,
                nroComprobante = string.IsNullOrWhiteSpace(serieDoc) ? numeroDoc : $"{serieDoc}-{numeroDoc}",
                fechaEmision = reader["DocuEmision"] == DBNull.Value ? null : Convert.ToDateTime(reader["DocuEmision"], CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                fechaVencimiento = FormatearFechaReader(reader, "DocuFechaPago"),
                fechaPago = FormatearFechaReader(reader, "DocuFechaPago"),
                clienteId = reader["ClienteId"] == DBNull.Value ? (long?)null : Convert.ToInt64(reader["ClienteId"], CultureInfo.InvariantCulture),
                clienteRazon = reader["ClienteRazon"]?.ToString()?.Trim() ?? string.Empty,
                clienteRuc = reader["ClienteRuc"]?.ToString()?.Trim() ?? string.Empty,
                clienteDni = reader["ClienteDni"]?.ToString()?.Trim() ?? string.Empty,
                direccionFiscal = reader["DireccionFiscal"]?.ToString()?.Trim() ?? string.Empty,
                subTotal = reader["DocuSubTotal"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuSubTotal"], CultureInfo.InvariantCulture),
                igv = reader["DocuIgv"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuIgv"], CultureInfo.InvariantCulture),
                total = reader["DocuTotal"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuTotal"], CultureInfo.InvariantCulture),
                saldo = reader["DocuSaldo"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuSaldo"], CultureInfo.InvariantCulture),
                docuEstado,
                estadoSunat = reader["EstadoSunat"]?.ToString()?.Trim() ?? string.Empty,
                anuladoPorDocuId = tieneRelacionadoAnulacion ? relacionadoId : (long?)null,
                anuladoPorDocuSerie = tieneRelacionadoAnulacion ? relacionadoSerie : string.Empty,
                anuladoPorDocuNumero = tieneRelacionadoAnulacion ? relacionadoNumero : string.Empty,
                anuladoPorNroComprobante = tieneRelacionadoAnulacion ? relacionadoNro : string.Empty,
                documentoAnulacion = tieneRelacionadoAnulacion
                    ? new
                    {
                        docuId = relacionadoId,
                        documento = reader["DocuRelacionadoDocumento"]?.ToString()?.Trim() ?? string.Empty,
                        tipoCodigo = reader["DocuRelacionadoTipoCodigo"]?.ToString()?.Trim() ?? string.Empty,
                        docuSerie = relacionadoSerie,
                        docuNumero = relacionadoNumero,
                        nroComprobante = relacionadoNro,
                        fechaVencimiento = FormatearFechaReader(reader, "DocuRelacionadoFechaPago"),
                        fechaPago = FormatearFechaReader(reader, "DocuRelacionadoFechaPago"),
                        docuEstado = reader["DocuRelacionadoEstado"]?.ToString()?.Trim() ?? string.Empty,
                        estadoSunat = reader["DocuRelacionadoEstadoSunat"]?.ToString()?.Trim() ?? string.Empty
                    }
                    : null,
                codigoSunat = reader["CodigoSunat"]?.ToString()?.Trim() ?? string.Empty,
                mensajeSunat = reader["MensajeSunat"]?.ToString()?.Trim() ?? string.Empty,
                docuHash = reader["DocuHash"]?.ToString()?.Trim() ?? string.Empty,
                pdfUrl = reader["DocuPdfUrl"]?.ToString()?.Trim() ?? string.Empty,
                xmlUrl = reader["DocuXmlUrl"]?.ToString()?.Trim() ?? string.Empty,
                cdrUrl = reader["DocuCdrUrl"]?.ToString()?.Trim() ?? string.Empty,
                formaPago = reader["FormaPago"]?.ToString()?.Trim() ?? string.Empty,
                condicion = reader["DocuCondicion"]?.ToString()?.Trim() ?? string.Empty,
                concepto = reader["DocuConcepto"]?.ToString()?.Trim() ?? string.Empty,
                origenModulo = reader["DocuAsociado"]?.ToString()?.Trim() ?? string.Empty,
                totalDetalles = reader["TotalDetalles"] == DBNull.Value ? 0 : Convert.ToInt32(reader["TotalDetalles"], CultureInfo.InvariantCulture)
            });
        }

        return Ok(new
        {
            ok = true,
            page,
            pageSize,
            totalRows,
            items
        });
    }

    [AllowAnonymous]
    [HttpGet("facturas-servicio/{docuId:long}", Name = "GetFacturaServicioEmitida")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.NotFound)]
    public async Task<IActionResult> ObtenerFacturaServicioEmitida(long docuId, CancellationToken cancellationToken = default)
    {
        if (docuId <= 0)
        {
            return NotFound(new
            {
                ok = false,
                mensaje = "Factura de servicio no encontrada."
            });
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, new
            {
                ok = false,
                mensaje = "No se encontró la cadena de conexión para obtener la factura de servicio."
            });
        }

        await using var con = new SqlConnection(connectionString);
        await con.OpenAsync(cancellationToken);
        const string docuFechaPagoSelect = "w.DocuFechaPago,";
        const string ncDocuFechaPagoSelect = "nw.DocuFechaPago,";

        var sqlCabecera = $"""
            SELECT TOP (1)
                d.DocuId,
                d.NotaId,
                d.CompaniaId,
                d.DocuDocumento,
                d.DocuSerie,
                d.DocuNumero,
                d.DocuRegistro,
                d.DocuEmision,
                {docuFechaPagoSelect}
                d.ClienteId,
                COALESCE(NULLIF(LTRIM(RTRIM(w.ClienteRazon)), ''), c.ClienteRazon, '') AS ClienteRazon,
                COALESCE(NULLIF(LTRIM(RTRIM(w.ClienteRuc)), ''), c.ClienteRuc, '') AS ClienteRuc,
                COALESCE(NULLIF(LTRIM(RTRIM(w.ClienteDni)), ''), c.ClienteDni, '') AS ClienteDni,
                COALESCE(NULLIF(LTRIM(RTRIM(w.DireccionFiscal)), ''), c.ClienteDireccion, '') AS DireccionFiscal,
                d.DocuCondicion,
                d.DocuLetras,
                d.DocuSubTotal,
                d.DocuIgv,
                d.DocuTotal,
                d.DocuSaldo,
                d.DocuUsuario,
                d.DocuEstado,
                d.TipoCodigo,
                d.DocuAdicional,
                d.DocuAsociado,
                d.DocuConcepto,
                d.DocuNroGuia,
                d.DocuHash,
                ISNULL(w.DocuPdfUrl, '') AS DocuPdfUrl,
                ISNULL(w.DocuXmlUrl, '') AS DocuXmlUrl,
                ISNULL(w.DocuCdrUrl, '') AS DocuCdrUrl,
                d.EstadoSunat,
                d.ICBPER,
                d.CodigoSunat,
                d.MensajeSunat,
                d.DocuSubTotal AS DocuGravada,
                CAST(0 AS decimal(18, 2)) AS DocuDescuento,
                d.FormaPago,
                d.EntidadBancaria,
                d.NroOperacion,
                d.Efectivo,
                d.Deposito,
                nc.DocuId AS DocuRelacionadoId,
                nc.DocuDocumento AS DocuRelacionadoDocumento,
                nc.DocuSerie AS DocuRelacionadoSerie,
                nc.DocuNumero AS DocuRelacionadoNumero,
                nc.DocuFechaPago AS DocuRelacionadoFechaPago,
                nc.TipoCodigo AS DocuRelacionadoTipoCodigo,
                nc.DocuEstado AS DocuRelacionadoEstado,
                nc.EstadoSunat AS DocuRelacionadoEstadoSunat
            FROM DocumentoVenta d
            OUTER APPLY (
                SELECT TOP (1)
                    n.DocuId,
                    n.DocuDocumento,
                    n.DocuSerie,
                    n.DocuNumero,
                    {ncDocuFechaPagoSelect}
                    n.TipoCodigo,
                    n.DocuEstado,
                    n.EstadoSunat
                FROM DocumentoVenta n
                LEFT JOIN DocumentoVentaCpeWeb nw ON nw.DocuId = n.DocuId
                WHERE n.TipoCodigo = '07'
                  AND (
                        LTRIM(RTRIM(ISNULL(n.DocuAsociado, ''))) = CONVERT(VARCHAR(30), d.DocuId)
                        OR LTRIM(RTRIM(ISNULL(n.DocuNroGuia, ''))) = CONCAT(LTRIM(RTRIM(ISNULL(d.DocuSerie, ''))), '-', LTRIM(RTRIM(ISNULL(d.DocuNumero, ''))))
                      )
                ORDER BY
                    CASE WHEN LTRIM(RTRIM(ISNULL(n.EstadoSunat, ''))) = 'ENVIADO' THEN 0 ELSE 1 END,
                    n.DocuId DESC
            ) nc
            LEFT JOIN DocumentoVentaCpeWeb w ON w.DocuId = d.DocuId
            LEFT JOIN Cliente c ON c.ClienteId = d.ClienteId
            WHERE d.DocuId = @DocuId
              AND d.TipoCodigo = '01'
              AND LTRIM(RTRIM(ISNULL(d.DocuDocumento, ''))) = 'FACTURA'
              AND (
                    UPPER(LTRIM(RTRIM(ISNULL(d.DocuCondicion, '')))) = @CondicionFacturaServicio
                    OR UPPER(LTRIM(RTRIM(ISNULL(d.DocuAsociado, '')))) = @MarcaFacturaServicio
                    OR EXISTS (
                        SELECT 1
                        FROM DetalleDocumento ds
                        LEFT JOIN Producto p ON p.IdProducto = ds.IdProducto
                        WHERE ds.DocuId = d.DocuId
                          AND (
                                UPPER(LTRIM(RTRIM(ISNULL(ds.DetalleUM, '')))) = 'ZZ'
                                OR UPPER(LTRIM(RTRIM(ISNULL(p.AplicaINV, '')))) <> 'S'
                              )
                    )
                  );
            """;

        await using var descripcionColumnCommand = new SqlCommand("SELECT COL_LENGTH('dbo.DetalleDocumento', 'DetalleDescripcion')", con);
        var tieneDescripcion = await descripcionColumnCommand.ExecuteScalarAsync(cancellationToken) is not DBNull;
        var descripcionDetalle = tieneDescripcion
            ? "COALESCE(NULLIF(LTRIM(RTRIM(dd.DetalleDescripcion)), ''), p.ProductoNombre, '')"
            : "COALESCE(p.ProductoNombre, '')";
        var sqlDetalle = $"""
            SELECT
                dd.DetalleId,
                dd.DocuId,
                dd.IdProducto,
                p.ProductoCodigo,
                p.ProductoNombre,
                p.AplicaINV,
                s.NombreSublinea,
                s.CodigoSunat,
                dd.DetalleCantidad,
                dd.DetallPrecio,
                dd.DetalleImporte,
                dd.DetalleNotaId,
                dd.DetalleUM,
                dd.ValorUM,
                {descripcionDetalle} AS DetalleDescripcion
            FROM DetalleDocumento dd
            LEFT JOIN Producto p ON p.IdProducto = dd.IdProducto
            LEFT JOIN Sublinea s ON s.IdSubLinea = p.IdSubLinea
            WHERE dd.DocuId = @DocuId
            ORDER BY dd.DetalleId ASC;
            """;

        object? cabecera = null;
        await using (var cmd = new SqlCommand(sqlCabecera, con))
        {
            cmd.Parameters.AddWithValue("@DocuId", docuId);
            cmd.Parameters.AddWithValue("@MarcaFacturaServicio", DocuAsociadoFacturaServicioOse);
            cmd.Parameters.AddWithValue("@CondicionFacturaServicio", DocuCondicionFacturaServicio);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var serieDoc = reader["DocuSerie"]?.ToString()?.Trim() ?? string.Empty;
                var numeroDoc = reader["DocuNumero"]?.ToString()?.Trim() ?? string.Empty;
                var total = reader["DocuTotal"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuTotal"], CultureInfo.InvariantCulture);
                var saldo = reader["DocuSaldo"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuSaldo"], CultureInfo.InvariantCulture);
                var montoDetraccion = total > saldo ? total - saldo : 0m;
                var docuEstado = reader["DocuEstado"]?.ToString()?.Trim() ?? string.Empty;
                var relacionadoId = reader["DocuRelacionadoId"] == DBNull.Value ? 0L : Convert.ToInt64(reader["DocuRelacionadoId"], CultureInfo.InvariantCulture);
                var relacionadoSerie = reader["DocuRelacionadoSerie"]?.ToString()?.Trim() ?? string.Empty;
                var relacionadoNumero = reader["DocuRelacionadoNumero"]?.ToString()?.Trim() ?? string.Empty;
                var relacionadoNro = string.IsNullOrWhiteSpace(relacionadoSerie) ? relacionadoNumero : $"{relacionadoSerie}-{relacionadoNumero}";
                var tieneRelacionadoAnulacion = relacionadoId > 0 && string.Equals(docuEstado, "ANULADO", StringComparison.OrdinalIgnoreCase);

                cabecera = new
                {
                    docuId = Convert.ToInt64(reader["DocuId"], CultureInfo.InvariantCulture),
                    notaId = reader["NotaId"] == DBNull.Value ? (long?)null : Convert.ToInt64(reader["NotaId"], CultureInfo.InvariantCulture),
                    companiaId = reader["CompaniaId"] == DBNull.Value ? (int?)null : Convert.ToInt32(reader["CompaniaId"], CultureInfo.InvariantCulture),
                    documento = reader["DocuDocumento"]?.ToString()?.Trim() ?? string.Empty,
                    tipoCodigo = reader["TipoCodigo"]?.ToString()?.Trim() ?? string.Empty,
                    docuSerie = serieDoc,
                    docuNumero = numeroDoc,
                    serie = serieDoc,
                    numero = numeroDoc,
                    nroComprobante = string.IsNullOrWhiteSpace(serieDoc) ? numeroDoc : $"{serieDoc}-{numeroDoc}",
                    fechaRegistro = reader["DocuRegistro"] == DBNull.Value ? null : Convert.ToDateTime(reader["DocuRegistro"], CultureInfo.InvariantCulture).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    fechaEmision = reader["DocuEmision"] == DBNull.Value ? null : Convert.ToDateTime(reader["DocuEmision"], CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    fechaVencimiento = FormatearFechaReader(reader, "DocuFechaPago"),
                    fechaPago = FormatearFechaReader(reader, "DocuFechaPago"),
                    clienteId = reader["ClienteId"] == DBNull.Value ? (long?)null : Convert.ToInt64(reader["ClienteId"], CultureInfo.InvariantCulture),
                    clienteRazon = reader["ClienteRazon"]?.ToString()?.Trim() ?? string.Empty,
                    clienteRuc = reader["ClienteRuc"]?.ToString()?.Trim() ?? string.Empty,
                    clienteDni = reader["ClienteDni"]?.ToString()?.Trim() ?? string.Empty,
                    direccionFiscal = reader["DireccionFiscal"]?.ToString()?.Trim() ?? string.Empty,
                    condicion = reader["DocuCondicion"]?.ToString()?.Trim() ?? string.Empty,
                    letras = reader["DocuLetras"]?.ToString()?.Trim() ?? string.Empty,
                    subTotal = reader["DocuSubTotal"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuSubTotal"], CultureInfo.InvariantCulture),
                    igv = reader["DocuIgv"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuIgv"], CultureInfo.InvariantCulture),
                    total,
                    saldo,
                    montoDetraccion,
                    usuario = reader["DocuUsuario"]?.ToString()?.Trim() ?? string.Empty,
                    docuEstado,
                    adicional = reader["DocuAdicional"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuAdicional"], CultureInfo.InvariantCulture),
                    asociado = reader["DocuAsociado"]?.ToString()?.Trim() ?? string.Empty,
                    concepto = reader["DocuConcepto"]?.ToString()?.Trim() ?? string.Empty,
                    nroGuia = reader["DocuNroGuia"]?.ToString()?.Trim() ?? string.Empty,
                    hashCpe = reader["DocuHash"]?.ToString()?.Trim() ?? string.Empty,
                    pdfUrl = reader["DocuPdfUrl"]?.ToString()?.Trim() ?? string.Empty,
                    xmlUrl = reader["DocuXmlUrl"]?.ToString()?.Trim() ?? string.Empty,
                    cdrUrl = reader["DocuCdrUrl"]?.ToString()?.Trim() ?? string.Empty,
                    estadoSunat = reader["EstadoSunat"]?.ToString()?.Trim() ?? string.Empty,
                    anuladoPorDocuId = tieneRelacionadoAnulacion ? relacionadoId : (long?)null,
                    anuladoPorDocuSerie = tieneRelacionadoAnulacion ? relacionadoSerie : string.Empty,
                    anuladoPorDocuNumero = tieneRelacionadoAnulacion ? relacionadoNumero : string.Empty,
                    anuladoPorNroComprobante = tieneRelacionadoAnulacion ? relacionadoNro : string.Empty,
                    documentoAnulacion = tieneRelacionadoAnulacion
                        ? new
                        {
                            docuId = relacionadoId,
                            documento = reader["DocuRelacionadoDocumento"]?.ToString()?.Trim() ?? string.Empty,
                            tipoCodigo = reader["DocuRelacionadoTipoCodigo"]?.ToString()?.Trim() ?? string.Empty,
                            docuSerie = relacionadoSerie,
                            docuNumero = relacionadoNumero,
                            nroComprobante = relacionadoNro,
                            fechaVencimiento = FormatearFechaReader(reader, "DocuRelacionadoFechaPago"),
                            fechaPago = FormatearFechaReader(reader, "DocuRelacionadoFechaPago"),
                            docuEstado = reader["DocuRelacionadoEstado"]?.ToString()?.Trim() ?? string.Empty,
                            estadoSunat = reader["DocuRelacionadoEstadoSunat"]?.ToString()?.Trim() ?? string.Empty
                        }
                        : null,
                    icbper = reader["ICBPER"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["ICBPER"], CultureInfo.InvariantCulture),
                    codigoSunat = reader["CodigoSunat"]?.ToString()?.Trim() ?? string.Empty,
                    mensajeSunat = reader["MensajeSunat"]?.ToString()?.Trim() ?? string.Empty,
                    gravada = reader["DocuGravada"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuGravada"], CultureInfo.InvariantCulture),
                    descuento = reader["DocuDescuento"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuDescuento"], CultureInfo.InvariantCulture),
                    formaPago = reader["FormaPago"]?.ToString()?.Trim() ?? string.Empty,
                    entidadBancaria = reader["EntidadBancaria"]?.ToString()?.Trim() ?? string.Empty,
                    nroOperacion = reader["NroOperacion"]?.ToString()?.Trim() ?? string.Empty,
                    efectivo = reader["Efectivo"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["Efectivo"], CultureInfo.InvariantCulture),
                    deposito = reader["Deposito"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["Deposito"], CultureInfo.InvariantCulture)
                };
            }
        }

        if (cabecera is null)
        {
            return NotFound(new
            {
                ok = false,
                mensaje = "Factura de servicio no encontrada."
            });
        }

        var detalles = new List<object>();
        await using (var cmd = new SqlCommand(sqlDetalle, con))
        {
            cmd.Parameters.AddWithValue("@DocuId", docuId);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                detalles.Add(new
                {
                    detalleId = reader["DetalleId"] == DBNull.Value ? 0L : Convert.ToInt64(reader["DetalleId"], CultureInfo.InvariantCulture),
                    docuId = reader["DocuId"] == DBNull.Value ? 0L : Convert.ToInt64(reader["DocuId"], CultureInfo.InvariantCulture),
                    idProducto = reader["IdProducto"] == DBNull.Value ? (long?)null : Convert.ToInt64(reader["IdProducto"], CultureInfo.InvariantCulture),
                    codigoProducto = reader["ProductoCodigo"]?.ToString()?.Trim() ?? string.Empty,
                    productoNombre = reader["ProductoNombre"]?.ToString()?.Trim() ?? string.Empty,
                    aplicaInv = reader["AplicaINV"]?.ToString()?.Trim() ?? string.Empty,
                    sublinea = reader["NombreSublinea"]?.ToString()?.Trim() ?? string.Empty,
                    codigoSunat = reader["CodigoSunat"]?.ToString()?.Trim() ?? string.Empty,
                    descripcion = reader["DetalleDescripcion"]?.ToString()?.Trim() ?? string.Empty,
                    unidadMedida = reader["DetalleUM"]?.ToString()?.Trim() ?? string.Empty,
                    cantidad = reader["DetalleCantidad"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DetalleCantidad"], CultureInfo.InvariantCulture),
                    precio = reader["DetallPrecio"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DetallPrecio"], CultureInfo.InvariantCulture),
                    importe = reader["DetalleImporte"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DetalleImporte"], CultureInfo.InvariantCulture),
                    valorUM = reader["ValorUM"] == DBNull.Value ? 1m : Convert.ToDecimal(reader["ValorUM"], CultureInfo.InvariantCulture),
                    detalleNotaId = reader["DetalleNotaId"] == DBNull.Value ? (long?)null : Convert.ToInt64(reader["DetalleNotaId"], CultureInfo.InvariantCulture)
                });
            }
        }

        return Ok(new
        {
            ok = true,
            cabecera,
            detalles
        });
    }

    [AllowAnonymous]
    [HttpPatch("facturas-servicio/{docuId:long}/archivos", Name = "ActualizarArchivosFacturaServicio")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.NotFound)]
    public async Task<IActionResult> ActualizarArchivosFacturaServicio(long docuId, [FromBody] ActualizarArchivosFacturaServicioRequest? request, CancellationToken cancellationToken = default)
    {
        if (docuId <= 0)
        {
            return NotFound(new
            {
                ok = false,
                mensaje = "Factura de servicio no encontrada."
            });
        }

        request ??= new ActualizarArchivosFacturaServicioRequest();

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, new
            {
                ok = false,
                mensaje = "No se encontró la cadena de conexión para actualizar archivos de la factura de servicio."
            });
        }

        const string sql = """
            DECLARE @Existe bit = 0;

            SELECT TOP (1) @Existe = 1
            FROM DocumentoVenta d
            WHERE d.DocuId = @DocuId
              AND d.TipoCodigo = '01'
              AND LTRIM(RTRIM(ISNULL(d.DocuDocumento, ''))) = 'FACTURA'
              AND (
                    UPPER(LTRIM(RTRIM(ISNULL(d.DocuCondicion, '')))) = @CondicionFacturaServicio
                    OR UPPER(LTRIM(RTRIM(ISNULL(d.DocuAsociado, '')))) = @MarcaFacturaServicio
                    OR EXISTS (
                        SELECT 1
                        FROM DetalleDocumento ds
                        LEFT JOIN Producto p ON p.IdProducto = ds.IdProducto
                        WHERE ds.DocuId = d.DocuId
                          AND (
                                UPPER(LTRIM(RTRIM(ISNULL(ds.DetalleUM, '')))) = 'ZZ'
                                OR UPPER(LTRIM(RTRIM(ISNULL(p.AplicaINV, '')))) <> 'S'
                              )
                    )
                  );

            IF @Existe = 1
            BEGIN
                UPDATE DocumentoVentaCpeWeb
                SET DocuPdfUrl = CASE WHEN @DocuPdfUrl IS NULL THEN DocuPdfUrl ELSE @DocuPdfUrl END,
                    DocuXmlUrl = CASE WHEN @DocuXmlUrl IS NULL THEN DocuXmlUrl ELSE @DocuXmlUrl END,
                    DocuCdrUrl = CASE WHEN @DocuCdrUrl IS NULL THEN DocuCdrUrl ELSE @DocuCdrUrl END
                WHERE DocuId = @DocuId;

                IF @@ROWCOUNT = 0
                BEGIN
                    INSERT INTO DocumentoVentaCpeWeb (DocuId, DocuPdfUrl, DocuXmlUrl, DocuCdrUrl)
                    VALUES (@DocuId, @DocuPdfUrl, @DocuXmlUrl, @DocuCdrUrl);
                END
            END

            SELECT CASE WHEN @Existe = 1 THEN 1 ELSE 0 END;
            """;

        await using var con = new SqlConnection(connectionString);
        await using var cmd = new SqlCommand(sql, con);
        cmd.Parameters.AddWithValue("@DocuId", docuId);
        cmd.Parameters.AddWithValue("@DocuPdfUrl", NormalizarUrlDocumento(request.DOCU_PDF_URL ?? request.PdfUrl));
        cmd.Parameters.AddWithValue("@DocuXmlUrl", NormalizarUrlDocumento(request.DOCU_XML_URL ?? request.XmlUrl));
        cmd.Parameters.AddWithValue("@DocuCdrUrl", NormalizarUrlDocumento(request.DOCU_CDR_URL ?? request.CdrUrl));
        cmd.Parameters.AddWithValue("@MarcaFacturaServicio", DocuAsociadoFacturaServicioOse);
        cmd.Parameters.AddWithValue("@CondicionFacturaServicio", DocuCondicionFacturaServicio);

        await con.OpenAsync(cancellationToken);
        var filas = Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        if (filas <= 0)
        {
            return NotFound(new
            {
                ok = false,
                mensaje = "Factura de servicio no encontrada."
            });
        }

        return Ok(new
        {
            ok = true,
            docuId,
            pdfUrl = request.DOCU_PDF_URL ?? request.PdfUrl ?? string.Empty,
            xmlUrl = request.DOCU_XML_URL ?? request.XmlUrl ?? string.Empty,
            cdrUrl = request.DOCU_CDR_URL ?? request.CdrUrl ?? string.Empty,
            mensaje = "URLs de archivos actualizadas."
        });
    }

    [HttpPost("documentos/{docuId:long}/recuperar-cdr")]
    public async Task<IActionResult> RecuperarCdrFactura(long docuId, CancellationToken cancellationToken)
    {
        if (!int.TryParse(User.FindFirstValue("companiaId"), out var companiaId) || companiaId <= 0) return Forbid();
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString)) return StatusCode(500, new { mensaje = "No está configurada la conexión a la base de datos." });
        await using var con = new SqlConnection(connectionString);
        await con.OpenAsync(cancellationToken);
        const string sql = """
            SELECT d.DocuSerie, d.DocuNumero, c.CompaniaRUC, w.DocuCdrUrl
            FROM DocumentoVenta d
            INNER JOIN Compania c ON c.CompaniaId = d.CompaniaId
            LEFT JOIN DocumentoVentaCpeWeb w ON w.DocuId = d.DocuId
            WHERE d.DocuId = @DocuId AND d.CompaniaId = @CompaniaId AND d.TipoCodigo = '01'
            """;
        string serie, numero, ruc, existing;
        await using (var cmd = new SqlCommand(sql, con))
        {
            cmd.Parameters.AddWithValue("@DocuId", docuId);
            cmd.Parameters.AddWithValue("@CompaniaId", companiaId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return NotFound(new { mensaje = "Factura no encontrada." });
            serie = reader["DocuSerie"]?.ToString()?.Trim() ?? "";
            numero = reader["DocuNumero"]?.ToString()?.Trim() ?? "";
            ruc = reader["CompaniaRUC"]?.ToString()?.Trim() ?? "";
            existing = reader["DocuCdrUrl"]?.ToString()?.Trim() ?? "";
        }
        if (!string.IsNullOrWhiteSpace(existing)) return Ok(new { ok = true, cdrUrl = existing, mensaje = "La factura ya tiene un CDR registrado." });
        if (!Regex.IsMatch(ruc, @"^\d{11}$") || !Regex.IsMatch(serie, @"^[A-Za-z0-9]{4}$") || !Regex.IsMatch(numero, @"^\d{1,8}$"))
            return BadRequest(new { mensaje = "La factura no tiene RUC, serie o número válidos." });
        var credenciales = AplicarFallbackCredencialesSunat(await _mediator.ObtenerCredencialesSunatAsync(companiaId, cancellationToken));
        if (string.IsNullOrWhiteSpace(credenciales?.UsuarioSOL) || string.IsNullOrWhiteSpace(credenciales.ClaveSOL))
            return BadRequest(new { mensaje = "La compañía no tiene credenciales OSE configuradas." });
        var proceso = ResolverTipoProcesoDesdeCredenciales(credenciales);
        if (proceso is < 1 or > 3) return BadRequest(new { mensaje = "El ambiente CPE configurado no es válido." });
        byte[] cdr;
        try
        {
            cdr = await _cpeGateway.ConsultarCdrAsync(ruc, credenciales.UsuarioSOL.Trim(), credenciales.ClaveSOL.Trim(), proceso, serie, numero, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "No se pudo recuperar el CDR de la factura {DocuId}.", docuId);
            var detalle = ex switch
            {
                CdrConsultaException cpeError => cpeError.Message,
                HttpRequestException => "No se pudo conectar al OSE desde el servidor.",
                InvalidOperationException error when error.Message is "El XML recibido no es un CDR." or "El CDR recibido corresponde a otro comprobante." or "El CDR recibido no contiene un XML válido." => error.Message,
                _ => "No se pudo procesar la respuesta del OSE."
            };
            return StatusCode(502, new { mensaje = detalle });
        }
        await using var stream = new MemoryStream(cdr);
        var url = await _cpeStorage.SaveAsync(stream, "cdr.xml", cancellationToken);
        const string guardar = """
            UPDATE DocumentoVentaCpeWeb SET DocuCdrUrl = @Url WHERE DocuId = @DocuId AND NULLIF(LTRIM(RTRIM(DocuCdrUrl)), '') IS NULL;
            IF NOT EXISTS (SELECT 1 FROM DocumentoVentaCpeWeb WHERE DocuId = @DocuId)
                INSERT INTO DocumentoVentaCpeWeb (DocuId, DocuCdrUrl) VALUES (@DocuId, @Url);
            SELECT DocuCdrUrl FROM DocumentoVentaCpeWeb WHERE DocuId = @DocuId;
            """;
        await using var save = new SqlCommand(guardar, con);
        save.Parameters.AddWithValue("@DocuId", docuId);
        save.Parameters.AddWithValue("@Url", url);
        var saved = (await save.ExecuteScalarAsync(cancellationToken))?.ToString() ?? url;
        return Ok(new { ok = true, cdrUrl = saved, mensaje = "CDR recuperado y guardado." });
    }

    [AllowAnonymous]
    [HttpPost("documentos/{docuId:long}/sincronizar-archivos-cpe", Name = "SincronizarArchivosFacturaCpe")]
    [HttpPost("facturas-servicio/{docuId:long}/sincronizar-archivos-ose", Name = "SincronizarArchivosFacturaServicioOse")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.NotFound)]
    public async Task<IActionResult> SincronizarArchivosFacturaServicioOse(long docuId, CancellationToken cancellationToken = default)
    {
        if (docuId <= 0)
        {
            return NotFound(new
            {
                ok = false,
                mensaje = "Factura no encontrada."
            });
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, new
            {
                ok = false,
                mensaje = "No se encontró la cadena de conexión para sincronizar archivos de la factura."
            });
        }

        const string sqlBuscar = """
            SELECT TOP (1)
                d.DocuId,
                d.DocuSerie,
                d.DocuNumero,
                d.TipoCodigo,
                c.CompaniaRUC,
                COALESCE(configuracion.ValorNum, 3) AS TIPO_PROCESO
            FROM DocumentoVenta d
            LEFT JOIN Compania c ON c.CompaniaId = d.CompaniaId
            OUTER APPLY
            (
                SELECT TOP (1) ValorNum
                FROM dbo.Indicador
                WHERE CompaniaId = d.CompaniaId
                  AND Area = 'CPE'
                  AND TipoIndicador = 2
                  AND IdIndicador IS NULL
                  AND Descripcion = 'TIPO_PROCESO_CPE'
                ORDER BY Id DESC
            ) configuracion
            WHERE d.DocuId = @DocuId
              AND d.TipoCodigo = '01'
              AND LTRIM(RTRIM(ISNULL(d.DocuDocumento, ''))) = 'FACTURA';
            """;

        const string sqlActualizar = """
            UPDATE DocumentoVentaCpeWeb
            SET DocuXmlUrl = CASE WHEN NULLIF(@DocuXmlUrl, '') IS NULL THEN DocuXmlUrl ELSE @DocuXmlUrl END,
                DocuCdrUrl = CASE WHEN NULLIF(@DocuCdrUrl, '') IS NULL THEN DocuCdrUrl ELSE @DocuCdrUrl END
            WHERE DocuId = @DocuId;

            IF @@ROWCOUNT = 0
            BEGIN
                INSERT INTO DocumentoVentaCpeWeb (DocuId, DocuXmlUrl, DocuCdrUrl)
                VALUES (@DocuId, @DocuXmlUrl, @DocuCdrUrl);
            END
            """;

        await using var con = new SqlConnection(connectionString);
        await con.OpenAsync(cancellationToken);

        EnviarFacturaRequest requestArchivos;
        int tipoProceso;
        await using (var cmd = new SqlCommand(sqlBuscar, con))
        {
            cmd.Parameters.AddWithValue("@DocuId", docuId);

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                return NotFound(new
                {
                    ok = false,
                    mensaje = "Factura no encontrada."
                });
            }

            var serie = reader["DocuSerie"]?.ToString()?.Trim() ?? string.Empty;
            var numero = reader["DocuNumero"]?.ToString()?.Trim() ?? string.Empty;
            requestArchivos = new EnviarFacturaRequest
            {
                NRO_DOCUMENTO_EMPRESA = reader["CompaniaRUC"]?.ToString()?.Trim() ?? string.Empty,
                COD_TIPO_DOCUMENTO = reader["TipoCodigo"]?.ToString()?.Trim() ?? "01",
                NRO_COMPROBANTE = string.IsNullOrWhiteSpace(serie) ? numero : $"{serie}-{numero}"
            };

            tipoProceso = reader["TIPO_PROCESO"] == DBNull.Value
                ? 3
                : Convert.ToInt32(reader["TIPO_PROCESO"], CultureInfo.InvariantCulture);
            if (tipoProceso < 1 || tipoProceso > 3)
            {
                tipoProceso = 3;
            }
        }

        await AdjuntarUrlsArchivosCpeAsync(requestArchivos, null, tipoProceso, cancellationToken);

        if (string.IsNullOrWhiteSpace(requestArchivos.XmlUrl) && string.IsNullOrWhiteSpace(requestArchivos.CdrUrl))
        {
            return NotFound(new
            {
                ok = false,
                docuId,
                mensaje = "No se encontraron XML/CDR locales para sincronizar."
            });
        }

        await using (var cmd = new SqlCommand(sqlActualizar, con))
        {
            cmd.Parameters.AddWithValue("@DocuId", docuId);
            cmd.Parameters.AddWithValue("@DocuXmlUrl", (object?)requestArchivos.XmlUrl ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@DocuCdrUrl", (object?)requestArchivos.CdrUrl ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        return Ok(new
        {
            ok = true,
            docuId,
            xmlUrl = requestArchivos.XmlUrl ?? string.Empty,
            cdrUrl = requestArchivos.CdrUrl ?? string.Empty,
            pdfUrl = string.Empty,
            mensaje = "XML/CDR sincronizados."
        });
    }

    [AllowAnonymous]
    [HttpPost("boleta/enviar", Name = "EnviarBoletaElectronica")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    [ProducesResponseType((int)HttpStatusCode.InternalServerError)]
    public async Task<IActionResult> EnviarBoletaElectronica([FromBody] EnviarFacturaRequest? request, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Payload requerido.",
                errores = new[] { "El body del request es obligatorio." }
            });
        }

        if (TryAplicarErrorForzadoEnvioDocumento("boleta/enviar", out var respuestaForzadaBoleta))
        {
            return respuestaForzadaBoleta!;
        }

        var requestBoleta = NormalizarRequestBoleta(request);
        var errores = ValidarRequestBoleta(requestBoleta);
        if (errores.Count > 0)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Existen campos obligatorios faltantes o inválidos para enviar la boleta.",
                errores
            });
        }

        var tipoProceso = ParseTipoProceso(requestBoleta.TIPO_PROCESO);
        if (!tipoProceso.HasValue || tipoProceso.Value < 1 || tipoProceso.Value > 3)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "TIPO_PROCESO inválido.",
                errores = new[] { "TIPO_PROCESO debe ser 1 (producción), 2 (homologación) o 3 (beta)." }
            });
        }

        try
        {
            return Ok(await EjecutarEnvioBoletaAsync(requestBoleta, tipoProceso.Value, cancellationToken));
        }
        catch (Exception ex)
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, NormalizarRespuestaFactura(
                null,
                $"Error al enviar boleta: {ex.Message}"));
        }
    }

    private async Task<string> ObtenerCorrelativoNotaCreditoServicioAsync(
        EnviarFacturaRequest request,
        string serieNc,
        CancellationToken cancellationToken)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("No se encontró la cadena de conexión.");
        }

        await using var con = new SqlConnection(connectionString);
        await con.OpenAsync(cancellationToken);

        const string sql = """
            SELECT ISNULL(MAX(CONVERT(INT, CASE
                WHEN LEN(RTRIM(ISNULL(DocuNumero, ''))) >= 8
                 AND RIGHT(ISNULL(DocuNumero, ''), 8) NOT LIKE '%[^0-9]%'
                THEN RIGHT(DocuNumero, 8)
                ELSE '0'
            END)), 0)
            FROM DocumentoVenta
            WHERE TipoCodigo = '07'
              AND DocuDocumento = 'NOTA DE CREDITO'
              AND LTRIM(RTRIM(ISNULL(DocuSerie, ''))) = @Serie
              AND (@CompaniaId <= 0 OR CompaniaId = @CompaniaId);
            """;

        await using var cmd = new SqlCommand(sql, con);
        cmd.Parameters.AddWithValue("@Serie", serieNc);
        cmd.Parameters.AddWithValue("@CompaniaId", request.COMPANIA_ID ?? 0);

        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        var maxBd = result == null || result == DBNull.Value
            ? 0
            : Convert.ToInt32(result, CultureInfo.InvariantCulture);
        var next = maxBd + 1;

        return $"{serieNc}-{next:00000000}";
    }

    private static int ObtenerMaximoCorrelativoArchivosCpe(
        string ruc,
        string tipoDocumento,
        string serie,
        int tipoProceso)
    {
        if (string.IsNullOrWhiteSpace(ruc) ||
            string.IsNullOrWhiteSpace(tipoDocumento) ||
            string.IsNullOrWhiteSpace(serie))
        {
            return 0;
        }

        var max = 0;
        var rutas = new[]
        {
            CpeRutaResolver.ResolverRutaTrabajo(tipoProceso),
            Path.Combine(AppContext.BaseDirectory, "xml-pruebas", "nota-credito")
        };

        foreach (var ruta in rutas.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(ruta))
            {
                continue;
            }

            var prefijo = $"{ruc}-{tipoDocumento}-{serie}-";
            foreach (var archivo in Directory.EnumerateFiles(ruta, prefijo + "*.*", SearchOption.TopDirectoryOnly))
            {
                var nombre = Path.GetFileNameWithoutExtension(archivo);
                if (!nombre.StartsWith(prefijo, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var numeroTexto = nombre[prefijo.Length..];
                if (int.TryParse(numeroTexto, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numero))
                {
                    max = Math.Max(max, numero);
                }
            }
        }

        return max;
    }

    [AllowAnonymous]
    [HttpPost("credito/enviar", Name = "EnviarNotaCreditoElectronica")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    [ProducesResponseType((int)HttpStatusCode.BadRequest)]
    [ProducesResponseType((int)HttpStatusCode.InternalServerError)]
    public async Task<IActionResult> EnviarNotaCreditoElectronica([FromBody] EnviarFacturaRequest? request, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Payload requerido.",
                errores = new[] { "El body del request es obligatorio." }
            });
        }

        if (TryAplicarErrorForzadoEnvioDocumento("credito/enviar", out var respuestaForzadaNc))
        {
            return respuestaForzadaNc!;
        }
      
        var requestNotaCredito = NormalizarRequestNotaCredito(request);
        AplicarFechaActualNotaCredito(requestNotaCredito);
        var esReenvio = !string.IsNullOrWhiteSpace(requestNotaCredito.NRO_COMPROBANTE)
            && requestNotaCredito.DOCU_ID is > 0
            && await EsDocumentoVentaTipoAsync(requestNotaCredito.DOCU_ID.Value, "07", cancellationToken);
        if (!esReenvio)
        {
            var serieNc = await ObtenerSerieNotaCreditoMaquinaAsync(requestNotaCredito.MachineName, cancellationToken);
            if (string.IsNullOrWhiteSpace(serieNc))
                return BadRequest(new { ok = false, mensaje = "La computadora no tiene una serie de nota de crédito válida en MAQUINAS." });
            requestNotaCredito.NRO_COMPROBANTE = await ObtenerCorrelativoNotaCreditoServicioAsync(
                requestNotaCredito,
                serieNc,
                cancellationToken
            );
        }
        var itemsSinCodigoSunat = AplicarCodigoSunatFallback(requestNotaCredito, CodigoSunatNotaCreditoFallback);
        if (itemsSinCodigoSunat.Count > 0)
        {
            _logger.LogWarning(
                "Falta Codigo SUNAT en {Cantidad} item(s) de nota de crédito: {Items}. Se usará {CodigoFallback} temporalmente.",
                itemsSinCodigoSunat.Count,
                string.Join(", ", itemsSinCodigoSunat),
                CodigoSunatNotaCreditoFallback);
        }

        var errores = ValidarRequestNotaCredito(requestNotaCredito);
        if (errores.Count > 0)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "Existen campos obligatorios faltantes o inválidos para enviar la nota de crédito.",
                errores
            });
        }

        var tipoProceso = ParseTipoProceso(requestNotaCredito.TIPO_PROCESO);
        if (!tipoProceso.HasValue || tipoProceso.Value < 1 || tipoProceso.Value > 3)
        {
            return BadRequest(new
            {
                ok = false,
                mensaje = "TIPO_PROCESO inválido.",
                errores = new[] { "TIPO_PROCESO debe ser 1 (producción), 2 (homologación) o 3 (beta)." }
            });
        }

        try
        {
            return Ok(await EjecutarEnvioNotaCreditoAsync(requestNotaCredito, tipoProceso.Value, cancellationToken));
        }
        catch (Exception ex)
        {
            return StatusCode((int)HttpStatusCode.InternalServerError, NormalizarRespuestaFactura(
                null,
                $"Error al enviar nota de crédito: {ex.Message}"));
        }
    }

   [AllowAnonymous]
[HttpPost("factura-servicio/credito/enviar", Name = "EnviarNotaCreditoFacturaServicioOse")]
[HttpPost("/api/v1/factura-servicio/credito/enviar")]
[ProducesResponseType((int)HttpStatusCode.OK)]
[ProducesResponseType((int)HttpStatusCode.BadRequest)]
[ProducesResponseType((int)HttpStatusCode.InternalServerError)]
public async Task<IActionResult> EnviarNotaCreditoFacturaServicioOse(
    [FromBody] EnviarFacturaRequest? request,
    CancellationToken cancellationToken)
{
    if (request is null)
    {
        return BadRequest(new
        {
            ok = false,
            mensaje = "Payload requerido.",
            errores = new[] { "El body del request es obligatorio." }
        });
    }

    if (TryAplicarErrorForzadoEnvioDocumento("factura-servicio/credito/enviar", out var respuestaForzadaNc))
    {
        return respuestaForzadaNc!;
    }

    NormalizarNotaCreditoServicioOse(request);
    var requestNotaCredito = NormalizarRequestNotaCredito(request);
    AplicarFechaActualNotaCredito(requestNotaCredito);

    var tipoProceso = ParseTipoProceso(requestNotaCredito.TIPO_PROCESO);
    if (!tipoProceso.HasValue || tipoProceso.Value < 1 || tipoProceso.Value > 3)
    {
        return BadRequest(new
        {
            ok = false,
            mensaje = "TIPO_PROCESO inválido.",
            errores = new[] { "TIPO_PROCESO debe ser 1 (producción), 2 (homologación) o 3 (beta)." }
        });
    }

    var serieNc = await ObtenerSerieNotaCreditoMaquinaAsync(requestNotaCredito.MachineName, cancellationToken);
    if (string.IsNullOrWhiteSpace(serieNc))
        return BadRequest(new { ok = false, mensaje = "La computadora no tiene una serie de nota de crédito válida en MAQUINAS." });

    requestNotaCredito.NRO_COMPROBANTE =
        await ObtenerCorrelativoNotaCreditoServicioAsync(
            requestNotaCredito,
            serieNc,
            cancellationToken);

    var itemsSinCodigoSunat = AplicarCodigoSunatFallback(
        requestNotaCredito,
        CodigoSunatNotaCreditoFallback);

    if (itemsSinCodigoSunat.Count > 0)
    {
        _logger.LogWarning(
            "Falta Codigo SUNAT en {Cantidad} item(s) de nota de crédito de servicio: {Items}. Se usará {CodigoFallback} temporalmente.",
            itemsSinCodigoSunat.Count,
            string.Join(", ", itemsSinCodigoSunat),
            CodigoSunatNotaCreditoFallback);
    }

    var errores = ValidarRequestNotaCredito(requestNotaCredito);
    if (errores.Count > 0)
    {
        return BadRequest(new
        {
            ok = false,
            mensaje = "Existen campos obligatorios faltantes o inválidos para enviar la nota de crédito para factura de servicio.",
            errores
        });
    }

    var preparacionBd = await PrepararNotaCreditoServicioEnBdAsync(
        requestNotaCredito,
        cancellationToken);
    if (!preparacionBd.Ok)
    {
        return BadRequest(new
        {
            ok = false,
            mensaje = preparacionBd.Mensaje
        });
    }

    requestNotaCredito.DOCU_ID = preparacionBd.DocuId;
    requestNotaCredito.NRO_COMPROBANTE = preparacionBd.NroComprobante;

    try
    {
        return Ok(await EjecutarEnvioNotaCreditoAsync(
            requestNotaCredito,
            tipoProceso.Value,
            cancellationToken));
    }
    catch (Exception ex)
    {
        return StatusCode((int)HttpStatusCode.InternalServerError, NormalizarRespuestaFactura(
            null,
            $"Error al enviar nota de crédito para factura de servicio: {ex.Message}"));
    }
}

    [AllowAnonymous]
    [HttpGet("credenciales-sunat/{companiaId:int}", Name = "GetCredencialesSunat")]
    [ProducesResponseType(typeof(CredencialesSunat), (int)HttpStatusCode.OK)]
    public async Task<IActionResult> ObtenerCredencialesSunat(int companiaId, CancellationToken cancellationToken)
    {
        if (companiaId <= 0)
        {
            return BadRequest("CompaniaId debe ser mayor a 0.");
        }

        var resultado = await _mediator.ObtenerCredencialesSunatAsync(companiaId, cancellationToken);
        if (resultado is null)
        {
            return NotFound();
        }

        // Nunca devolvemos claves ni el PFX al navegador. El backend es quien los usa para firmar.
        return Ok(new
        {
            resultado.UsuarioSOL,
            CertificadoPFX = resultado.CertificadoPFX,
            resultado.Entorno,
            TieneCertificado = !string.IsNullOrWhiteSpace(resultado.CertificadoPFX)
        });
    }

    [Authorize]
    [RequestSizeLimit(MaxCertificateSizeBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxCertificateSizeBytes)]
    [HttpPost("credenciales-sunat", Name = "GuardarCredencialesSunat")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> GuardarCredencialesSunat([FromForm] GuardarCredencialesSunatRequest request, CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return BadRequest("Request requerido.");
        }

        if (request.CompaniaId <= 0)
        {
            return BadRequest("CompaniaId debe ser mayor a 0.");
        }

        if (string.IsNullOrWhiteSpace(request.UsuarioSOL))
        {
            return BadRequest("UsuarioSOL es requerido.");
        }

        if (string.IsNullOrWhiteSpace(request.ClaveSOL))
        {
            return BadRequest("ClaveSOL es requerido.");
        }

        if (string.IsNullOrWhiteSpace(request.ClaveCertificado))
        {
            return BadRequest("ClaveCertificado es requerido.");
        }

        if (request.Entorno <= 0)
        {
            return BadRequest("Entorno debe ser mayor a 0.");
        }

        if (request.Certificado is null || request.Certificado.Length == 0)
        {
            return BadRequest("Debe enviar el archivo del certificado.");
        }

        if (request.Certificado.Length > MaxCertificateSizeBytes)
        {
            return BadRequest($"El certificado excede el límite de {MaxCertificateSizeBytes / (1024 * 1024)} MB.");
        }

        var extension = Path.GetExtension(request.Certificado.FileName);
        if (!AllowedCertificateExtensions.Contains(extension))
        {
            return BadRequest("Solo se permiten archivos .p12 o .pfx.");
        }

        await using var stream = request.Certificado.OpenReadStream();
        await using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, cancellationToken);
        var certificadoBytes = memory.ToArray();
        if (certificadoBytes.Length == 0)
        {
            return BadRequest("El certificado no contiene datos.");
        }
        var certificadoBase64 = Convert.ToBase64String(certificadoBytes);

        var ok = await _mediator.GuardarCredencialesSunatAsync(
            request.CompaniaId,
            request.UsuarioSOL.Trim(),
            request.ClaveSOL.Trim(),
            certificadoBase64,
            request.ClaveCertificado.Trim(),
            request.Entorno,
            cancellationToken);

        return Ok(new { ok });
    }

    [AllowAnonymous]
    [HttpGet("{id:long}/detalles", Name = "GetNotaPedidoDetalles")]
    [ProducesResponseType(typeof(IReadOnlyList<DetalleNota>), (int)HttpStatusCode.OK)]
    public async Task<ActionResult<IReadOnlyList<DetalleNota>>> ObtenerDetalles(
        long id,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        return Ok(await _mediator.ListarDetalleAsync(id, page, pageSize, cancellationToken));
    }

    [Authorize]
    [HttpPost("register", Name = "RegisterNotaPedido")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> RegistrarNotaPedido([FromBody] NotaPedido notaPedido, CancellationToken cancellationToken)
    {
        return Ok(await _mediator.InsertarAsync(notaPedido, cancellationToken));
    }

    [Authorize]
    [HttpPost("register-with-detail", Name = "RegisterNotaPedidoConDetalle")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> RegistrarNotaPedidoConDetalle([FromBody] JsonElement body, CancellationToken cancellationToken)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return BadRequest("Se requiere un JSON objeto con Nota/nota o requestDetalle.");
        }

        var hasNotaObject = body.TryGetProperty("Nota", out _) || body.TryGetProperty("nota", out _);
        if (hasNotaObject)
        {
            var request = JsonSerializer.Deserialize<NotaPedidoConDetalleRequest>(body.GetRawText(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (request?.Nota is null)
            {
                return BadRequest("NotaPedido requerida.");
            }
            var detalles = request.Detalles ?? new List<DetalleNota>();
            AplicarReglaTributariaDocumento(request.Nota, detalles);
            var clienteDocumento = await ObtenerDatosClienteDocumentoConFallbackAsync(request.Nota.ClienteId, cancellationToken);
            var vdataNota = BuildOrdenPayload(request.Nota, detalles, clienteDocumento);
            var resultado = await _mediator.RegistrarOrdenAsync(vdataNota, cancellationToken);
            if (EsPagoVarios(request.Nota))
            {
                await ForzarPendientePagoVariosAsync(resultado, cancellationToken);
            }
            if (EsFactura(request.Nota.NotaDocu))
            {
                var respuestaSunat = await IntentarEmitirFacturaDesdeOrdenAsync(request.Nota, detalles, resultado, cancellationToken);
                return Ok(new
                {
                    resultado,
                    cod_sunat = ObtenerValorNormalizadoRespuesta(respuestaSunat, "cod_sunat"),
                    msj_sunat = ObtenerValorNormalizadoRespuesta(respuestaSunat, "msj_sunat"),
                    aceptado = ObtenerValorNormalizadoRespuesta(respuestaSunat, "aceptado"),
                    hash_cdr = ObtenerValorNormalizadoRespuesta(respuestaSunat, "hash_cdr"),
                    cdr_recibido = ObtenerValorNormalizadoRespuesta(respuestaSunat, "cdr_recibido"),
                    cdr_base64 = ObtenerValorNormalizadoRespuesta(respuestaSunat, "cdr_base64"),
                    sunat = respuestaSunat
                });
            }
            if (EsBoleta(request.Nota.NotaDocu))
            {
                var respuestaSunat = await IntentarEmitirBoletaDesdeOrdenAsync(request.Nota, detalles, resultado, cancellationToken);
                return Ok(new
                {
                    resultado,
                    cod_sunat = ObtenerValorNormalizadoRespuesta(respuestaSunat, "cod_sunat"),
                    msj_sunat = ObtenerValorNormalizadoRespuesta(respuestaSunat, "msj_sunat"),
                    aceptado = ObtenerValorNormalizadoRespuesta(respuestaSunat, "aceptado"),
                    hash_cdr = ObtenerValorNormalizadoRespuesta(respuestaSunat, "hash_cdr"),
                    cdr_recibido = ObtenerValorNormalizadoRespuesta(respuestaSunat, "cdr_recibido"),
                    cdr_base64 = ObtenerValorNormalizadoRespuesta(respuestaSunat, "cdr_base64"),
                    sunat = respuestaSunat
                });
            }

            return Ok(resultado);
        }

        var vdata = BuildOrdenPayload(body);
        return Ok(await _mediator.RegistrarOrdenAsync(vdata, cancellationToken));
    }

    [Authorize]
    [HttpDelete("{id:long}", Name = "EliminarNotaPedido")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> EliminarNotaPedido(
        long id,
        [FromBody] EliminarNotaPedidoRequest? request,
        CancellationToken cancellationToken)
    {
        if (id <= 0)
            return BadRequest(new { ok = false, mensaje = "Nota de pedido inválida." });

        var area = User.FindFirstValue("area")?.Trim();
        var esGerencia = string.Equals(area, "GERENCIA Y ADMINISTRACION", StringComparison.OrdinalIgnoreCase);
        if (!esGerencia)
        {
            var clave = request?.Clave?.Trim();
            if (string.IsNullOrWhiteSpace(clave))
                return BadRequest(new { ok = false, mensaje = "Ingrese la clave de administrador." });

            await using var con = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
            await con.OpenAsync(cancellationToken);
            await using var validarClave = new SqlCommand("""
                SELECT TOP (1) 1
                  FROM Usuarios
                 WHERE dbo.desincrectar(UsuarioClave) = @Clave
                   AND Administrador = 1;
                """, con);
            validarClave.Parameters.AddWithValue("@Clave", clave);
            if (await validarClave.ExecuteScalarAsync(cancellationToken) is null)
                return Unauthorized(new { ok = false, mensaje = "Clave de administrador inválida." });
        }

        try
        {
            if (!await _mediator.EliminarAsync(id, cancellationToken))
                return NotFound(new { ok = false, mensaje = "No se encontró la nota de pedido." });

            return Ok(new { ok = true, mensaje = "Nota de pedido eliminada." });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { ok = false, mensaje = ex.Message });
        }
        catch (SqlException)
        {
            return Conflict(new { ok = false, mensaje = "La nota tiene movimientos relacionados y no se puede eliminar." });
        }
    }

    [Authorize]
    [HttpPost("crearOrden", Name = "CrearOrden")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> RegistrarOrden(JsonElement body, CancellationToken cancellationToken)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return BadRequest("Se requiere un JSON objeto con Nota/nota o requestDetalle.");
        }

        var hasNotaObject = body.TryGetProperty("Nota", out _) || body.TryGetProperty("nota", out _);
        if (hasNotaObject)
        {
            var request = JsonSerializer.Deserialize<NotaPedidoConDetalleRequest>(body.GetRawText(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (request?.Nota is null)
            {
                return BadRequest("NotaPedido requerida.");
            }
            if (request.TotalObsOriginal is decimal totalObs)
            {
                if (!int.TryParse(User.FindFirstValue("companiaId"), out var companyId) || companyId <= 0 || request.Nota.CompaniaId != companyId)
                    return Forbid();
                if (!string.Equals(request.Nota.ConceptoOBS?.Trim(), "VENTA", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(request.Nota.NotaTransaccion))
                    return BadRequest(new { ok = false, mensaje = "La validación OBS requiere una venta capturada y su transacción." });
                await using var connection = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
                await using var flagCommand = new SqlCommand(@"SELECT COUNT(*) FROM dbo.Indicador WHERE CompaniaId = @companyId AND Area = 'VENTAS' AND TipoIndicador = 1 AND IdIndicador IS NULL AND Descripcion = 'EDITAR_PRODUCTOS_OBS' AND ValorNum = 1", connection);
                flagCommand.Parameters.Add("@companyId", SqlDbType.Int).Value = companyId;
                await connection.OpenAsync(cancellationToken);
                if (Convert.ToInt32(await flagCommand.ExecuteScalarAsync(cancellationToken)) != 1)
                    return BadRequest(new { ok = false, mensaje = "La edición de productos OBS no está habilitada para esta compañía." });
                var items = request.Detalles ?? new List<DetalleNota>();
                var totalDetalle = Math.Round(items.Sum(item => (item.DetalleCantidad ?? 0m) * (item.DetallePrecio ?? 0m)) - (request.Nota.NotaDescuento ?? 0m), 2, MidpointRounding.AwayFromZero);
                if (totalObs <= 0 || totalObs != Math.Round(totalObs, 2) || (request.Nota.NotaDescuento ?? 0m) < 0 || items.Count == 0 || items.Any(item => item.IdProducto is null or <= 0 || item.DetalleCantidad is null or <= 0 || item.DetalleCantidad != Math.Truncate(item.DetalleCantidad.Value) || item.DetallePrecio is null or < 0) || totalDetalle != totalObs || request.Nota.NotaTotal != totalObs)
                    return BadRequest(new { ok = false, mensaje = "El total de los productos debe coincidir con el total original de OBS." });
            }
            if (RequiereSerieMaquina(request.Nota.NotaDocu))
            {
                var maquinaLimpia = request.MachineName?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(maquinaLimpia))
                {
                    return BadRequest(new { ok = false, mensaje = "No se detectó la computadora para asignar la serie." });
                }

                var serieMaquina = await ObtenerSerieMaquinaAsync(maquinaLimpia, request.Nota.NotaDocu!, cancellationToken);
                if (string.IsNullOrWhiteSpace(serieMaquina))
                {
                    return BadRequest(new { ok = false, mensaje = $"La máquina {maquinaLimpia} no tiene una serie configurada." });
                }

                request.Nota.NotaSerie = serieMaquina;
            }
            var detalles = request.Detalles ?? new List<DetalleNota>();
            AplicarReglaTributariaDocumento(request.Nota, detalles);
            var clienteDocumento = await ObtenerDatosClienteDocumentoConFallbackAsync(request.Nota.ClienteId, cancellationToken);
            var vdataNota = BuildOrdenPayload(request.Nota, detalles, clienteDocumento);
            var resultado = await _mediator.RegistrarOrdenAsync(vdataNota, cancellationToken);
            var notaIdRegistrada = ExtraerNotaIdDeRegistro(resultado);
            if (!notaIdRegistrada.HasValue || notaIdRegistrada.Value <= 0)
            {
                return Ok(new { resultado });
            }

            if (EsPagoVarios(request.Nota))
            {
                await ForzarPendientePagoVariosAsync(resultado, cancellationToken);
            }
            if (EsFactura(request.Nota.NotaDocu))
            {
                var respuestaSunat = await IntentarEmitirFacturaDesdeOrdenAsync(request.Nota, detalles, resultado, cancellationToken);
                return Ok(new
                {
                    resultado,
                    cod_sunat = ObtenerValorNormalizadoRespuesta(respuestaSunat, "cod_sunat"),
                    msj_sunat = ObtenerValorNormalizadoRespuesta(respuestaSunat, "msj_sunat"),
                    aceptado = ObtenerValorNormalizadoRespuesta(respuestaSunat, "aceptado"),
                    hash_cdr = ObtenerValorNormalizadoRespuesta(respuestaSunat, "hash_cdr"),
                    cdr_recibido = ObtenerValorNormalizadoRespuesta(respuestaSunat, "cdr_recibido"),
                    cdr_base64 = ObtenerValorNormalizadoRespuesta(respuestaSunat, "cdr_base64"),
                    sunat = respuestaSunat
                });
            }
            if (EsBoleta(request.Nota.NotaDocu))
            {
                var respuestaSunat = await IntentarEmitirBoletaDesdeOrdenAsync(request.Nota, detalles, resultado, cancellationToken);
                return Ok(new
                {
                    resultado,
                    cod_sunat = ObtenerValorNormalizadoRespuesta(respuestaSunat, "cod_sunat"),
                    msj_sunat = ObtenerValorNormalizadoRespuesta(respuestaSunat, "msj_sunat"),
                    aceptado = ObtenerValorNormalizadoRespuesta(respuestaSunat, "aceptado"),
                    hash_cdr = ObtenerValorNormalizadoRespuesta(respuestaSunat, "hash_cdr"),
                    cdr_recibido = ObtenerValorNormalizadoRespuesta(respuestaSunat, "cdr_recibido"),
                    cdr_base64 = ObtenerValorNormalizadoRespuesta(respuestaSunat, "cdr_base64"),
                    sunat = respuestaSunat
                });
            }

            return Ok(resultado);
        }

        var vdata = BuildOrdenPayload(body);
        return Ok(await _mediator.RegistrarOrdenAsync(vdata, cancellationToken));
    }

    [Authorize]
    [HttpPut("editarOrden", Name = "EditarOrden")]
    [ProducesResponseType((int)HttpStatusCode.OK)]
    public async Task<IActionResult> EditarOrden(JsonElement body, CancellationToken cancellationToken)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return BadRequest("Se requiere un JSON objeto con Nota/nota o requestDetalle.");
        }

        var hasNotaObject = body.TryGetProperty("Nota", out _) || body.TryGetProperty("nota", out _);
        if (hasNotaObject)
        {
            var request = JsonSerializer.Deserialize<NotaPedidoConDetalleRequest>(body.GetRawText(),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (request?.Nota is null)
            {
                return BadRequest("NotaPedido requerida.");
            }
            var detalles = request.Detalles ?? new List<DetalleNota>();
            AplicarReglaTributariaDocumento(request.Nota, detalles);
            var vdataNota = BuildEditarPayload(request.Nota, detalles);
            var resultado = await _mediator.EditarOrdenAsync(vdataNota, cancellationToken);
            if (EsResultadoEdicionExitosa(resultado))
            {
                await ActualizarTributacionPostEdicionAsync(request.Nota, detalles, cancellationToken);
            }
            return Ok(resultado);
        }

        var vdata = BuildEditarPayload(body);
        return Ok(await _mediator.EditarOrdenAsync(vdata, cancellationToken));
    }

    private string BuildOrdenPayload(NotaPedido nota, IEnumerable<DetalleNota> detalles, ClienteDocumentoInfo? clienteDocumento = null)
    {
        var detalleList = detalles == null ? new List<DetalleNota>() : new List<DetalleNota>(detalles);
        var xDocumento = string.IsNullOrWhiteSpace(nota.NotaDocu) ? "BOLETA" : nota.NotaDocu!;
        var icbper = nota.ICBPER ?? 0m;
        var totalDetalle = detalleList.Sum(x => x.DetalleImporte ?? 0m);
        var total = nota.NotaTotal ?? (totalDetalle + icbper);
        var calculoTributario = CalcularTributacionDocumento(xDocumento, total, icbper);
        var subtotal = calculoTributario.SubTotal;
        var igv = calculoTributario.Igv;

        var movilidad = nota.NotaMovilidad ?? 0m;
        var descuento = nota.NotaDescuento ?? 0m;
        var acuenta = nota.NotaAcuenta ?? 0m;
        var saldo = nota.NotaSaldo ?? 0m;
        var adicional = nota.NotaAdicional ?? 0m;
        var tarjeta = nota.NotaTarjeta ?? 0m;
        var pagar = nota.NotaPagar ?? total;
        var ganancia = nota.NotaGanancia ?? 0m;
        var xserie = nota.NotaSerie ?? string.Empty;
        var numero = nota.NotaNumero ?? string.Empty;
        var condicion = (nota.NotaCondicion ?? string.Empty).Trim();
        var esPagoVarios = string.Equals(condicion, "PAGO/VARIOS", StringComparison.OrdinalIgnoreCase);
        var formaPago = esPagoVarios ? "-" : nota.NotaFormaPago;
        var estadoNota = esPagoVarios ? "PENDIENTE" : (nota.NotaEstado ?? "PENDIENTE");
        // Defaults for uspinsertarNotaBweb fields not present in NotaPedido payloads
        var docuAdicional = 0m;
        var docuHash = string.Empty;
        var estadoSunat = "PENDIENTE";
        var docuSubtotal = calculoTributario.SubTotal;
        var docuIgv = calculoTributario.Igv;
        var usuarioId = nota.UsuarioId.GetValueOrDefault()
            .ToString(CultureInfo.InvariantCulture);
        var docuGravada = calculoTributario.Gravada;
        var entidadBancaria = esPagoVarios ? "-" : (nota.EntidadBancaria ?? "-");
        var nroOperacion = esPagoVarios ? string.Empty : (nota.NroOperacion ?? string.Empty);
        var efectivo = esPagoVarios ? 0m : (nota.Efectivo ?? pagar);
        var deposito = esPagoVarios ? 0m : (nota.Deposito ?? 0m);
        var esBoleta = string.Equals(xDocumento, "BOLETA", StringComparison.OrdinalIgnoreCase);
        var clienteRazon = clienteDocumento?.ClienteRazon ?? string.Empty;
        var clienteRuc = clienteDocumento?.ClienteRuc ?? string.Empty;
        var clienteDni = clienteDocumento?.ClienteDni ?? string.Empty;
        var direccionFiscal = !string.IsNullOrWhiteSpace(clienteDocumento?.DireccionFiscal)
            ? clienteDocumento!.DireccionFiscal
            : (nota.NotaDireccion ?? string.Empty);

        if (string.IsNullOrWhiteSpace(clienteRazon))
        {
            clienteRazon = "VARIOS";
        }

        if (esBoleta && string.IsNullOrWhiteSpace(clienteRuc) && string.IsNullOrWhiteSpace(clienteDni))
        {
            clienteDni = "00000000";
        }

        if (string.IsNullOrWhiteSpace(direccionFiscal))
        {
            direccionFiscal = "-";
        }

        var notaTransaccion = nota.NotaTransaccion ?? string.Empty;
        var miembro = string.IsNullOrWhiteSpace(nota.Miembro) ? clienteRazon : nota.Miembro!;
        var codigoCliente = nota.CodigoCliente ?? string.Empty;
        var conceptoObs = string.IsNullOrWhiteSpace(nota.ConceptoOBS) ? "VENTA" : nota.ConceptoOBS!;
        var estadoObs = string.IsNullOrWhiteSpace(nota.EstadoOBS) ? "EMITIDO" : nota.EstadoOBS!;
        var pv = string.IsNullOrWhiteSpace(nota.PV)
            ? $"{detalleList.Sum(x => x.DetallePV ?? 0m):0.##} PV"
            : nota.PV!;
        var image = nota.Image ?? string.Empty;
        var codigoRes = nota.CodigoRes ?? string.Empty;
        var responsable = nota.Responsable ?? string.Empty;

        var headerFields = new List<string?>
        {
            xDocumento,
            nota.ClienteId?.ToString(),
            nota.NotaUsuario,
            formaPago,
            condicion,
            nota.NotaDireccion,
            Format2(total),
            Format2(movilidad),
            Format2(descuento),
            Format2(total),
            Format2(acuenta),
            Format2(saldo),
            Format2(adicional),
            Format2(tarjeta),
            Format2(pagar),
            estadoNota,
            nota.CompaniaId?.ToString(),
            nota.NotaEntrega,
            nota.NotaConcepto,
            xserie,
            numero,
            Format2(ganancia),
            Letras.enletras(total.ToString("N2")) + "  SOLES",
            Format2(docuAdicional),
            docuHash,
            estadoSunat,
            Format2(docuSubtotal),
            Format2(docuIgv),
            usuarioId,
            notaTransaccion,
            miembro,
            codigoCliente,
            Format2(icbper),
            Format2(docuGravada),
            conceptoObs,
            estadoObs,
            pv,
            image,
            codigoRes,
            responsable,
            entidadBancaria,
            Format2(efectivo),
            Format2(deposito),
            nroOperacion
        };

        var vdata = string.Join("|", headerFields) + "[";

        for (int i = 0; i < detalleList.Count; i++)
        {
            var item = detalleList[i];
            var detailFields = new[]
            {
                Convert.ToInt32(item.IdProducto ?? 0).ToString(),
                Format2(item.DetalleCantidad ?? 0m),
                item.DetalleUm ?? string.Empty,
                item.DetalleDescripcion ?? string.Empty,
                Format4(item.DetalleCosto ?? 0m),
                Format2(item.DetallePrecio ?? 0m),
                Format2(item.DetallePV ?? 0m),
                Format2(item.DetalleSV ?? 0m),
                Format2(item.DetalleImporte ?? 0m),
                item.DetalleEstado ?? "PENDIENTE",
                Format4(item.ValorUM ?? 0m)
            };
            vdata += string.Join("|", detailFields);
            if (i < detalleList.Count - 1) vdata += ";";
        }
        return vdata;
    }

    private async Task ForzarPendientePagoVariosAsync(string resultado, CancellationToken cancellationToken)
    {
        var notaId = ObtenerNotaIdResultadoOrden(resultado);
        if (notaId <= 0)
            return;

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
            return;

        await using var con = new SqlConnection(connectionString);
        await using var cmd = new SqlCommand("""
            UPDATE NotaPedido
               SET NotaEstado = 'PENDIENTE',
                   NotaSaldo = NotaPagar,
                   NotaAcuenta = 0,
                   NotaFormaPago = '-',
                   EntidadBancaria = '-',
                   NroOperacion = '',
                   Efectivo = 0,
                   Deposito = 0
             WHERE NotaId = @NotaId
               AND LTRIM(RTRIM(ISNULL(NotaCondicion, ''))) = 'PAGO/VARIOS';

            UPDATE DocumentoVenta
               SET FormaPago = '-',
                   EntidadBancaria = '-',
                   NroOperacion = '',
                   Efectivo = 0,
                   Deposito = 0,
                   DocuSaldo = DocuTotal
             WHERE NotaId = @NotaId
               AND LTRIM(RTRIM(ISNULL(DocuCondicion, ''))) = 'PAGO/VARIOS';
            """, con);
        cmd.Parameters.AddWithValue("@NotaId", notaId);

        await con.OpenAsync(cancellationToken);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static long ObtenerNotaIdResultadoOrden(string resultado)
    {
        var first = (resultado ?? string.Empty).Split('¬')[0].Trim();
        return long.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out var notaId)
            ? notaId
            : 0;
    }

    private static bool EsPagoVarios(NotaPedido nota)
        => string.Equals((nota.NotaCondicion ?? string.Empty).Trim(), "PAGO/VARIOS", StringComparison.OrdinalIgnoreCase);

    private async Task<ClienteDocumentoInfo?> ObtenerDatosClienteDocumentoAsync(long? clienteId, CancellationToken cancellationToken)
    {
        if (!clienteId.HasValue || clienteId.Value <= 0)
        {
            return null;
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return null;
        }

        const string sql = """
            SELECT TOP (1)
                ClienteRazon,
                ClienteRuc,
                ClienteDni,
                ClienteDireccion
            FROM Cliente
            WHERE ClienteId = @ClienteId;
            """;

        await using var con = new SqlConnection(connectionString);
        await using var cmd = new SqlCommand(sql, con);
        cmd.Parameters.AddWithValue("@ClienteId", clienteId.Value);

        await con.OpenAsync(cancellationToken);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ClienteDocumentoInfo
        {
            ClienteRazon = reader["ClienteRazon"]?.ToString()?.Trim() ?? string.Empty,
            ClienteRuc = reader["ClienteRuc"]?.ToString()?.Trim() ?? string.Empty,
            ClienteDni = reader["ClienteDni"]?.ToString()?.Trim() ?? string.Empty,
            DireccionFiscal = reader["ClienteDireccion"]?.ToString()?.Trim() ?? string.Empty
        };
    }

    private async Task<ClienteDocumentoInfo?> ObtenerDatosClienteDocumentoConFallbackAsync(long? clienteId, CancellationToken cancellationToken)
    {
        var cliente = await ObtenerDatosClienteDocumentoAsync(clienteId, cancellationToken);
        var necesitaFallback = cliente is null ||
                               string.IsNullOrWhiteSpace(cliente.ClienteRazon) ||
                               string.IsNullOrWhiteSpace(cliente.DireccionFiscal) ||
                               (string.IsNullOrWhiteSpace(cliente.ClienteRuc) && string.IsNullOrWhiteSpace(cliente.ClienteDni));

        if (!necesitaFallback)
        {
            return cliente;
        }

        var clienteGenerico = await ObtenerDatosClienteDocumentoAsync(1, cancellationToken);
        if (clienteGenerico is null)
        {
            return cliente;
        }

        return new ClienteDocumentoInfo
        {
            ClienteRazon = !string.IsNullOrWhiteSpace(cliente?.ClienteRazon) ? cliente.ClienteRazon : clienteGenerico.ClienteRazon,
            ClienteRuc = !string.IsNullOrWhiteSpace(cliente?.ClienteRuc) ? cliente.ClienteRuc : clienteGenerico.ClienteRuc,
            ClienteDni = !string.IsNullOrWhiteSpace(cliente?.ClienteDni) ? cliente.ClienteDni : clienteGenerico.ClienteDni,
            DireccionFiscal = !string.IsNullOrWhiteSpace(cliente?.DireccionFiscal) ? cliente.DireccionFiscal : clienteGenerico.DireccionFiscal
        };
    }

    private string BuildEditarPayload(NotaPedido nota, IEnumerable<DetalleNota> detalles)
    {
        var detalleList = detalles == null ? new List<DetalleNota>() : new List<DetalleNota>(detalles);

        var headerFields = new List<string?>
        {
            nota.NotaId > 0 ? nota.NotaId.ToString() : "0",
            string.IsNullOrWhiteSpace(nota.NotaDocu) ? "BOLETA" : nota.NotaDocu!,
            nota.ClienteId?.ToString() ?? "0",
            FormatDateForSql(nota.NotaFecha),
            nota.NotaUsuario ?? string.Empty,
            nota.NotaFormaPago ?? string.Empty,
            nota.NotaCondicion ?? string.Empty,
            nota.UsuarioId.GetValueOrDefault().ToString(CultureInfo.InvariantCulture)
        };

        var detailParts = new List<string>();

        foreach (var item in detalleList)
        {
            var detailFields = new[]
            {
                Convert.ToInt32(item.IdProducto ?? 0).ToString(),
                Format2(item.DetalleCantidad ?? 0m),
                item.DetalleUm ?? string.Empty,
                item.DetalleDescripcion ?? string.Empty,
                Format2(item.DetalleCosto ?? 0m),
                Format2(item.DetallePrecio ?? 0m),
                Format2(item.DetalleImporte ?? 0m),
                item.DetalleEstado ?? "PENDIENTE",
                "0"
            };
            detailParts.Add(string.Join("|", detailFields));
        }

        return string.Join("|", headerFields) + "[" + string.Join(";", detailParts);
    }

    private string BuildOrdenPayload(JsonElement body)
    {
        string json = JsonSerializer.Serialize(body);
        dynamic res = JObject.Parse(json);
        var productoToken = res["requestDetalle"] ?? res["requestdetalle"] ?? res["detalles"] ?? res["Detalles"];
        var productoArray = productoToken as JArray;
        var producto = productoToken as JObject ?? new JObject();


        var docu = GetFirstString(res, "Documento", "NotaDocu", "Docu");
        if (string.IsNullOrWhiteSpace(docu)) docu = "BOLETA";
        var clienteId = GetFirstString(res, "ClienteId");
        var usuario = GetFirstString(res, "Usuario", "NotaUsuario");
        var formaPago = GetFirstString(res, "FormaPago", "NotaFormaPago");
        var condicion = GetFirstString(res, "Condicion", "NotaCondicion");
        var direccion = GetFirstString(res, "Direccion", "NotaDireccion");
        _ = GetFirstString(res, "Telefono", "NotaTelefono");
        var icbper = GetFirstDecimal(res, 0m, "ICBPER");
        var subtotalInformativo = GetFirstDecimal(res, 0m, "SubTotal", "NotaSubtotal", "DocuSubtotal");
        var movilidad = GetFirstDecimal(res, 0m, "Movilidad", "NotaMovilidad");
        var descuento = GetFirstDecimal(res, 0m, "Descuento", "NotaDescuento", "DocuDescuento");
        var total = GetFirstDecimal(res, 0m, "Total", "NotaTotal");
        if (total <= 0m)
        {
            total = SumarImporteDetalleJson(productoArray, producto) + icbper;
            if (total <= 0m && subtotalInformativo > 0m)
            {
                total = subtotalInformativo + icbper;
            }
        }
        var calculoTributario = CalcularTributacionDocumento(docu, total, icbper);
        var subtotal = calculoTributario.SubTotal;
        var acuenta = GetFirstDecimal(res, 0m, "Acuenta", "NotaAcuenta");
        var saldo = GetFirstDecimal(res, 0m, "Saldo", "NotaSaldo");
        var adicional = GetFirstDecimal(res, 0m, "Adicional", "NotaAdicional", "DocuAdicional");
        var tarjeta = GetFirstDecimal(res, 0m, "Tarjeta", "NotaTarjeta");
        var pagar = GetFirstDecimal(res, total, "Pagar", "NotaPagar", "PagoTotal");
        var estado = GetFirstString(res, "Estado", "NotaEstado", "EstadoSunat");
        if (string.IsNullOrWhiteSpace(estado)) estado = "PENDIENTE";
        var companiaId = GetFirstString(res, "CompaniaId");
        var entrega = GetFirstString(res, "Entrega", "NotaEntrega");
        var concepto = GetFirstString(res, "Concepto", "NotaConcepto");
        var serie = GetFirstString(res, "NotaSerie", "Serie");
        var numero = GetFirstString(res, "NotaNumero", "Numero");
        var ganancia = GetFirstDecimal(res, 0m, "Ganancia", "NotaGanancia");
        var letra = Letras.enletras(total.ToString("N2")) + "  SOLES";
        var docuAdicional = GetFirstDecimal(res, 0m, "DocuAdicional", "AdicionalDoc");
        var docuHash = GetFirstString(res, "DocuHash", "Hash");
        var estadoSunat = GetFirstString(res, "EstadoSunat");
        if (string.IsNullOrWhiteSpace(estadoSunat)) estadoSunat = "PENDIENTE";
        var docuSubtotal = calculoTributario.SubTotal;
        var igv = calculoTributario.Igv;
        var usuarioId = GetFirstString(res, "UsuarioId");
        if (string.IsNullOrWhiteSpace(usuarioId)) usuarioId = "0";
        var docuGravada = calculoTributario.Gravada;
        var notaTransaccion = GetFirstString(res, "NotaTransaccion", "Transaccion", "transactionNumber");
        var miembro = GetFirstString(res, "Miembro", "ClienteRazon", "ClienteRazonSocial", "RazonSocial");
        var codigoCliente = GetFirstString(res, "CodigoCliente", "CodigoMiembro", "memberCode");
        var conceptoObs = GetFirstString(res, "ConceptoOBS", "ConceptoObs");
        if (string.IsNullOrWhiteSpace(conceptoObs)) conceptoObs = "VENTA";
        var estadoObs = GetFirstString(res, "EstadoOBS", "EstadoObs");
        if (string.IsNullOrWhiteSpace(estadoObs)) estadoObs = "EMITIDO";
        var pv = GetFirstString(res, "PV", "Pvs");
        var image = GetFirstString(res, "Image", "Imagen");
        var codigoRes = GetFirstString(res, "CodigoRes", "CodigoResponsable");
        var responsable = GetFirstString(res, "Responsable");
        var entidadBancaria = GetFirstString(res, "EntidadBancaria");
        if (string.IsNullOrWhiteSpace(entidadBancaria)) entidadBancaria = "-";
        var nroOperacion = GetFirstString(res, "NroOperacion", "NumeroOperacion");
        var efectivo = GetFirstDecimal(res, pagar, "Efectivo");
        var deposito = GetFirstDecimal(res, 0m, "Deposito");
        _ = GetFirstString(res, "ClienteRuc", "Ruc");
        _ = GetFirstString(res, "ClienteDni", "Dni");
        _ = GetFirstString(res, "DireccionFiscal", "ClienteDireccion", "Direccion");

        var headerFields = new List<string?>
        {
            docu,
            clienteId,
            usuario,
            formaPago,
            condicion,
            direccion,
            Format2(total),
            Format2(movilidad),
            Format2(descuento),
            Format2(total),
            Format2(acuenta),
            Format2(saldo),
            Format2(adicional),
            Format2(tarjeta),
            Format2(pagar),
            estado,
            companiaId,
            entrega,
            concepto,
            serie,
            numero,
            Format2(ganancia),
            letra,
            Format2(docuAdicional),
            docuHash,
            estadoSunat,
            Format2(docuSubtotal),
            Format2(igv),
            usuarioId,
            notaTransaccion,
            miembro,
            codigoCliente,
            Format2(icbper),
            Format2(docuGravada),
            conceptoObs,
            estadoObs,
            pv,
            image,
            codigoRes,
            responsable,
            entidadBancaria,
            Format2(efectivo),
            Format2(deposito),
            nroOperacion
        };

        var vdata = string.Join("|", headerFields) + "[";

        var count = Convert.ToInt32(GetFirstDecimal(res, 0m, "Items"));
        if (count == 0)
        {
            if (productoArray != null) count = productoArray.Count;
            else count = producto.Properties().Count();
        }
        for (int i = 0; i < count; i++)
        {
            JToken? itemToken = null;
            if (productoArray != null)
            {
                if (i < productoArray.Count) itemToken = productoArray[i];
            }
            else
            {
                var fila = i.ToString();
                itemToken = producto[fila];
            }
            if (itemToken == null) continue;
            var item = itemToken;
            var detailFields = new[]
            {
                Convert.ToInt32(GetFirstDecimal(item, 0m, "productId", "IdProducto")).ToString(),
                Format2(GetFirstDecimal(item, 0m, "cantidad", "DetalleCantidad")),
                GetFirstString(item, "unidad", "DetalleUm"),
                GetFirstString(item, "producto", "DetalleDescripcion"),
                Format4(GetFirstDecimal(item, 0m, "costo", "DetalleCosto")),
                Format2(GetFirstDecimal(item, 0m, "precio", "DetallePrecio")),
                Format2(GetFirstDecimal(item, 0m, "detallePV", "DetallePV", "pv", "PV")),
                Format2(GetFirstDecimal(item, 0m, "detalleSV", "DetalleSV", "sv", "SV")),
                Format2(GetFirstDecimal(item, 0m, "importe", "DetalleImporte")),
                string.IsNullOrWhiteSpace(GetFirstString(item, "DetalleEstado", "estado"))
                    ? "PENDIENTE"
                    : GetFirstString(item, "DetalleEstado", "estado"),
                Format4(GetFirstDecimal(item, 0m, "valorUM", "ValorUM"))
            };
            vdata += string.Join("|", detailFields);
            if (i < count - 1) vdata += ";";
        }

        return vdata;
    }

    private string BuildEditarPayload(JsonElement body)
    {
        string json = JsonSerializer.Serialize(body);
        dynamic res = JObject.Parse(json);
        var productoToken = res["requestDetalle"] ?? res["requestdetalle"] ?? res["detalles"] ?? res["Detalles"];
        var productoArray = productoToken as JArray;
        var producto = productoToken as JObject ?? new JObject();

        var notaId = Convert.ToInt32(GetFirstDecimal(res, 0m, "NotaId", "NotaIDBR", "NotaIdbr", "IDBR"));
        var docu = GetFirstString(res, "Documento", "NotaDocu", "Docu");
        if (string.IsNullOrWhiteSpace(docu)) docu = "BOLETA";
        var clienteId = GetFirstString(res, "ClienteId");
        if (string.IsNullOrWhiteSpace(clienteId)) clienteId = "0";
        var notaFecha = NormalizeDateValue(GetFirstString(res, "NotaFecha", "Fecha", "fecha", "notaFecha"));
        var usuario = GetFirstString(res, "Usuario", "NotaUsuario");
        var formaPago = GetFirstString(res, "FormaPago", "NotaFormaPago");
        var condicion = GetFirstString(res, "Condicion", "NotaCondicion");

        var headerFields = new List<string?>
        {
            notaId.ToString(),
            docu,
            clienteId,
            notaFecha,
            usuario,
            formaPago,
            condicion
        };

        var detailParts = new List<string>();

        var count = Convert.ToInt32(GetFirstDecimal(res, 0m, "Items"));
        if (count == 0)
        {
            if (productoArray != null) count = productoArray.Count;
            else count = producto.Properties().Count();
        }
        for (int i = 0; i < count; i++)
        {
            JToken? itemToken = null;
            if (productoArray != null)
            {
                if (i < productoArray.Count) itemToken = productoArray[i];
            }
            else
            {
                var fila = i.ToString();
                itemToken = producto[fila];
            }
            if (itemToken == null) continue;
            var item = itemToken;

            var detailFields = new[]
            {
                Convert.ToInt32(GetFirstDecimal(item, 0m, "productId", "IdProducto")).ToString(),
                Format2(GetFirstDecimal(item, 0m, "cantidad", "DetalleCantidad")),
                GetFirstString(item, "unidad", "DetalleUm"),
                GetFirstString(item, "producto", "DetalleDescripcion"),
                Format2(GetFirstDecimal(item, 0m, "costo", "DetalleCosto")),
                Format2(GetFirstDecimal(item, 0m, "precio", "DetallePrecio")),
                Format2(GetFirstDecimal(item, 0m, "importe", "DetalleImporte")),
                string.IsNullOrWhiteSpace(GetFirstString(item, "DetalleEstado", "estado"))
                    ? "PENDIENTE"
                    : GetFirstString(item, "DetalleEstado", "estado"),
                "0"
            };
            detailParts.Add(string.Join("|", detailFields));
        }

        return string.Join("|", headerFields) + "[" + string.Join(";", detailParts);
    }

    private static string Format2(decimal value)
    {
        return FormatDecimalSinRedondeo(value);
    }

    private static string Format4(decimal value)
    {
        return FormatDecimalSinRedondeo(value);
    }

    private static string FormatDecimalSinRedondeo(decimal value)
    {
        return value.ToString("0.#############################", CultureInfo.InvariantCulture);
    }

    private static string FormatDateForSql(DateTime? value)
    {
        return (value ?? DateTime.Now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static string NormalizeDateValue(string rawDate)
    {
        if (DateTime.TryParse(rawDate, out var parsed))
        {
            return parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static string GetFirstString(dynamic obj, params string[] names)
    {
        foreach (var name in names)
        {
            try
            {
                var token = obj[name];
                if (token != null) return token.ToString();
            }
            catch { }
        }
        return string.Empty;
    }

    private static decimal GetFirstDecimal(dynamic obj, decimal fallback, params string[] names)
    {
        foreach (var name in names)
        {
            try
            {
                var token = obj[name];
                if (token != null) return Convert.ToDecimal(token);
            }
            catch { }
        }
        return fallback;
    }

    private static bool EsTicketNumerico(string ticket)
    {
        if (string.IsNullOrWhiteSpace(ticket))
        {
            return false;
        }

        foreach (var ch in ticket.Trim())
        {
            if (!char.IsDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static bool EsCodigoSunatConErrorSoap(string? codigoSunat)
    {
        if (string.IsNullOrWhiteSpace(codigoSunat))
        {
            return false;
        }

        return codigoSunat.Contains("env:Server", StringComparison.OrdinalIgnoreCase) ||
               codigoSunat.Contains("env:Client", StringComparison.OrdinalIgnoreCase);
    }

    private static string LimpiarBase64(string? valor)
    {
        if (string.IsNullOrWhiteSpace(valor))
        {
            return string.Empty;
        }

        return valor
            .Trim()
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);
    }

    private async Task<string?> ValidarCompletitudResumenBoletasAsync(
        EnviarResumenBoletasRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(request.CODIGO?.Trim(), "RC", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(request.TIPO_DOCUMENTO?.Trim(), "6", StringComparison.Ordinal))
        {
            return null;
        }

        var esBaja = ResolverEstadoResumen(request) == 3;

        if (!request.COMPANIA_ID.HasValue || request.COMPANIA_ID.Value <= 0 ||
            !DateTime.TryParseExact(
                request.FECHA_REFERENCIA?.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var fechaReferencia))
        {
            return esBaja
                ? "No se pudo validar la compañía y fecha de las boletas anuladas."
                : "No se pudo validar la compañía y fecha de las boletas pendientes.";
        }

        var detalle = request.detalle ?? new List<EnviarResumenBoletasDetalleRequest>();
        if (detalle.Any(item => item is null || !item.docuId.HasValue || item.docuId.Value <= 0))
        {
            return "No se envió el resumen: cada boleta debe incluir su identificador de DocumentoVenta.";
        }

        var idsEnviados = detalle.Select(item => item.docuId!.Value).ToList();
        var idsEnviadosUnicos = idsEnviados.ToHashSet();
        if (idsEnviados.Count != idsEnviadosUnicos.Count)
        {
            return "No se envió el resumen: el detalle contiene boletas duplicadas.";
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("Missing connection string: DefaultConnection");
        }

        var documentosElegibles = new Dictionary<int, string>();
        await using (var connection = new SqlConnection(connectionString))
        {
            await connection.OpenAsync(cancellationToken);

            if (esBaja)
            {
                await using (var fechaPendienteCommand = new SqlCommand(
                    @"SELECT MIN(CONVERT(date, DocuEmision))
                      FROM dbo.DocumentoVenta
                      WHERE CompaniaId = @CompaniaId
                        AND TipoCodigo = '03'
                        AND DocuEstado = 'ANULADO'
                        AND EstadoSunat = 'ENVIADO';",
                    connection))
                {
                    fechaPendienteCommand.Parameters.Add("@CompaniaId", SqlDbType.Int).Value = request.COMPANIA_ID.Value;
                    var fechaPendiente = await fechaPendienteCommand.ExecuteScalarAsync(cancellationToken);
                    var fechaMasAntigua = fechaPendiente is null || fechaPendiente == DBNull.Value
                        ? (DateTime?)null
                        : Convert.ToDateTime(fechaPendiente, CultureInfo.InvariantCulture).Date;

                    if (!fechaMasAntigua.HasValue)
                    {
                        return "No se envió la baja: ya no hay boletas anuladas pendientes para esa compañía.";
                    }

                    if (fechaReferencia.Date != fechaMasAntigua.Value)
                    {
                        return $"No se envió la baja: la fecha de referencia debe ser la más antigua pendiente ({fechaMasAntigua.Value:yyyy-MM-dd}). Actualiza el listado e intenta nuevamente.";
                    }
                }

                await using var bajasCommand = new SqlCommand(
                    @"SELECT DocuId, DocuSerie, DocuNumero
                      FROM dbo.DocumentoVenta
                      WHERE CompaniaId = @CompaniaId
                        AND TipoCodigo = '03'
                        AND DocuEstado = 'ANULADO'
                        AND EstadoSunat = 'ENVIADO'
                        AND DocuEmision >= @FechaInicio
                        AND DocuEmision < @FechaFin;",
                    connection);
                bajasCommand.Parameters.Add("@CompaniaId", SqlDbType.Int).Value = request.COMPANIA_ID.Value;
                bajasCommand.Parameters.Add("@FechaInicio", SqlDbType.Date).Value = fechaReferencia.Date;
                bajasCommand.Parameters.Add("@FechaFin", SqlDbType.Date).Value = fechaReferencia.Date.AddDays(1);

                await using var reader = await bajasCommand.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var docuId = Convert.ToInt32(reader["DocuId"], CultureInfo.InvariantCulture);
                    var serie = reader["DocuSerie"]?.ToString()?.Trim() ?? string.Empty;
                    var numero = reader["DocuNumero"]?.ToString()?.Trim() ?? string.Empty;
                    documentosElegibles[docuId] = $"{serie}-{numero}";
                }
            }
            else
            {
                await using var command = new SqlCommand(
                    @"SELECT DocuId, DocuSerie, DocuNumero
                      FROM dbo.DocumentoVenta
                      WHERE CompaniaId = @CompaniaId
                        AND TipoCodigo = '03'
                        AND EstadoSunat = 'PENDIENTE'
                        AND DocuEmision >= @FechaInicio
                        AND DocuEmision < @FechaFin
                        AND DocuEmision < CONVERT(date, GETDATE());",
                    connection);
                command.Parameters.Add("@CompaniaId", SqlDbType.Int).Value = request.COMPANIA_ID.Value;
                command.Parameters.Add("@FechaInicio", SqlDbType.Date).Value = fechaReferencia.Date;
                command.Parameters.Add("@FechaFin", SqlDbType.Date).Value = fechaReferencia.Date.AddDays(1);

                await using (var todayCommand = new SqlCommand("SELECT CONVERT(date, GETDATE());", connection))
                {
                    var fechaHoy = Convert.ToDateTime(
                        await todayCommand.ExecuteScalarAsync(cancellationToken),
                        CultureInfo.InvariantCulture).Date;
                    if (fechaReferencia.Date >= fechaHoy)
                    {
                        return "No se envió el resumen: las boletas emitidas hoy se habilitan para envío desde mañana.";
                    }
                }

                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var docuId = Convert.ToInt32(reader["DocuId"], CultureInfo.InvariantCulture);
                    var serie = reader["DocuSerie"]?.ToString()?.Trim() ?? string.Empty;
                    var numero = reader["DocuNumero"]?.ToString()?.Trim() ?? string.Empty;
                    documentosElegibles[docuId] = $"{serie}-{numero}";
                }
            }
        }

        var idsElegibles = documentosElegibles.Keys.ToHashSet();
        var faltantes = idsElegibles.Except(idsEnviadosUnicos).ToList();
        var noElegibles = idsEnviadosUnicos.Except(idsElegibles).ToList();
        if (faltantes.Count == 0 && noElegibles.Count == 0)
        {
            return null;
        }

        var numerosFaltantes = faltantes
            .Select(id => documentosElegibles[id])
            .Take(10)
            .ToList();
        var detalleFaltantes = numerosFaltantes.Count == 0
            ? string.Empty
            : $" Faltan: {string.Join(", ", numerosFaltantes)}";
        var masFaltantes = faltantes.Count > numerosFaltantes.Count ? "…" : string.Empty;

        var tipoLista = esBaja ? "boleta(s) de baja pendiente(s)" : "boleta(s) pendiente(s)";
        var tipoEnvio = esBaja ? "la baja" : "el resumen";
        return $"No se envió {tipoEnvio}: el detalle contiene {idsEnviadosUnicos.Count} boleta(s), " +
               $"pero hay {idsElegibles.Count} {tipoLista} para esa compañía y fecha." +
               $"{detalleFaltantes}{masFaltantes} Actualiza el listado e intenta nuevamente.";
    }

    private static List<string> ValidarRequestResumen(EnviarResumenBoletasRequest request)
    {
        var errores = new List<string>();
        AgregarErrorSiVacio(errores, request.NRO_DOCUMENTO_EMPRESA, "NRO_DOCUMENTO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.RAZON_SOCIAL, "RAZON_SOCIAL es requerido.");
        AgregarErrorSiVacio(errores, request.TIPO_DOCUMENTO, "TIPO_DOCUMENTO es requerido.");
        AgregarErrorSiVacio(errores, request.CODIGO, "CODIGO es requerido.");
        AgregarErrorSiVacio(errores, request.SERIE, "SERIE es requerido.");
        AgregarErrorSiVacio(errores, request.SECUENCIA, "SECUENCIA es requerido.");
        AgregarErrorSiVacio(errores, request.FECHA_REFERENCIA, "FECHA_REFERENCIA es requerido.");
        AgregarErrorSiVacio(errores, request.FECHA_DOCUMENTO, "FECHA_DOCUMENTO es requerido.");
        AgregarErrorSiVacio(errores, request.CONTRA_FIRMA, "CONTRA_FIRMA es requerido.");
        AgregarErrorSiVacio(errores, request.USUARIO_SOL_EMPRESA, "USUARIO_SOL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.PASS_SOL_EMPRESA, "PASS_SOL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.RUTA_PFX, "RUTA_PFX es requerido.");

        if (!EsFechaIsoValida(request.FECHA_REFERENCIA))
        {
            errores.Add("FECHA_REFERENCIA debe tener formato yyyy-MM-dd.");
        }

        if (!EsFechaIsoValida(request.FECHA_DOCUMENTO))
        {
            errores.Add("FECHA_DOCUMENTO debe tener formato yyyy-MM-dd.");
        }

        if (request.detalle is null || request.detalle.Count == 0)
        {
            errores.Add("detalle es requerido y debe contener al menos un elemento.");
            return errores;
        }

        for (int i = 0; i < request.detalle.Count; i++)
        {
            var item = request.detalle[i];
            if (item is null)
            {
                errores.Add($"detalle[{i}] no puede ser null.");
                continue;
            }

            if (!item.item.HasValue || item.item <= 0)
            {
                errores.Add($"detalle[{i}].item es requerido y debe ser mayor a 0.");
            }

            AgregarErrorSiVacio(errores, item.tipoComprobante, $"detalle[{i}].tipoComprobante es requerido.");
            AgregarErrorSiVacio(errores, item.nroComprobante, $"detalle[{i}].nroComprobante es requerido.");
            AgregarErrorSiVacio(errores, item.tipoDocumento, $"detalle[{i}].tipoDocumento es requerido.");
            AgregarErrorSiVacio(errores, item.nroDocumento, $"detalle[{i}].nroDocumento es requerido.");
            AgregarErrorSiVacio(errores, item.statu, $"detalle[{i}].statu es requerido.");
            AgregarErrorSiVacio(errores, item.codMoneda, $"detalle[{i}].codMoneda es requerido.");
        }

        return errores;
    }

    private static List<string> ValidarRequestBaja(EnviarResumenBoletasRequest request)
    {
        var errores = new List<string>();
        AgregarErrorSiVacio(errores, request.NRO_DOCUMENTO_EMPRESA, "NRO_DOCUMENTO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.RAZON_SOCIAL, "RAZON_SOCIAL es requerido.");
        AgregarErrorSiVacio(errores, request.TIPO_DOCUMENTO, "TIPO_DOCUMENTO es requerido.");
        AgregarErrorSiVacio(errores, request.SECUENCIA, "SECUENCIA es requerido.");
        AgregarErrorSiVacio(errores, request.FECHA_REFERENCIA, "FECHA_REFERENCIA es requerido.");
        AgregarErrorSiVacio(errores, request.FECHA_DOCUMENTO, "FECHA_DOCUMENTO es requerido.");
        AgregarErrorSiVacio(errores, request.CONTRA_FIRMA, "CONTRA_FIRMA es requerido.");
        AgregarErrorSiVacio(errores, request.USUARIO_SOL_EMPRESA, "USUARIO_SOL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.PASS_SOL_EMPRESA, "PASS_SOL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.RUTA_PFX, "RUTA_PFX es requerido.");

        if (!EsFechaIsoValida(request.FECHA_REFERENCIA))
        {
            errores.Add("FECHA_REFERENCIA debe tener formato yyyy-MM-dd.");
        }

        if (!EsFechaIsoValida(request.FECHA_DOCUMENTO))
        {
            errores.Add("FECHA_DOCUMENTO debe tener formato yyyy-MM-dd.");
        }

        if (request.detalle is null || request.detalle.Count == 0)
        {
            errores.Add("detalle es requerido y debe contener al menos un elemento.");
            return errores;
        }

        for (int i = 0; i < request.detalle.Count; i++)
        {
            var item = request.detalle[i];
            if (item is null)
            {
                errores.Add($"detalle[{i}] no puede ser null.");
                continue;
            }

            if (!item.item.HasValue || item.item <= 0)
            {
                errores.Add($"detalle[{i}].item es requerido y debe ser mayor a 0.");
            }

            AgregarErrorSiVacio(errores, item.tipoComprobante, $"detalle[{i}].tipoComprobante es requerido.");

            var (serie, numero) = ResolverSerieNumeroBaja(item);
            if (string.IsNullOrWhiteSpace(serie) || string.IsNullOrWhiteSpace(numero))
            {
                errores.Add($"detalle[{i}] debe incluir nroComprobante en formato SERIE-NUMERO o bien serie y numero.");
            }
        }

        return errores;
    }

    private static CPE_RESUMEN_BOLETA MapearResumenLegacy(EnviarResumenBoletasRequest request, int tipoProceso, string rutaPfxNormalizada)
    {
        var resumen = new CPE_RESUMEN_BOLETA
        {
            NRO_DOCUMENTO_EMPRESA = request.NRO_DOCUMENTO_EMPRESA?.Trim(),
            RAZON_SOCIAL = request.RAZON_SOCIAL?.Trim(),
            TIPO_DOCUMENTO = request.TIPO_DOCUMENTO?.Trim(),
            CODIGO = request.CODIGO?.Trim(),
            SERIE = request.SERIE?.Trim(),
            SECUENCIA = request.SECUENCIA?.Trim(),
            FECHA_REFERENCIA = request.FECHA_REFERENCIA?.Trim(),
            FECHA_DOCUMENTO = request.FECHA_DOCUMENTO?.Trim(),
            TIPO_PROCESO = tipoProceso,
            CONTRA_FIRMA = request.CONTRA_FIRMA?.Trim(),
            USUARIO_SOL_EMPRESA = request.USUARIO_SOL_EMPRESA?.Trim(),
            PASS_SOL_EMPRESA = request.PASS_SOL_EMPRESA?.Trim(),
            RUTA_PFX = rutaPfxNormalizada
        };

        foreach (var detalle in request.detalle ?? Enumerable.Empty<EnviarResumenBoletasDetalleRequest>())
        {
            resumen.detalle.Add(new CPE_RESUMEN_BOLETA_DETALLE
            {
                ITEM = detalle.item,
                TIPO_COMPROBANTE = detalle.tipoComprobante?.Trim(),
                NRO_COMPROBANTE = detalle.nroComprobante?.Trim(),
                TIPO_DOCUMENTO = detalle.tipoDocumento?.Trim(),
                NRO_DOCUMENTO = detalle.nroDocumento?.Trim(),
                TIPO_COMPROBANTE_REF = detalle.tipoComprobanteRef?.Trim(),
                NRO_COMPROBANTE_REF = detalle.nroComprobanteRef?.Trim(),
                STATU = detalle.statu?.Trim(),
                COD_MONEDA = detalle.codMoneda?.Trim(),
                TOTAL = detalle.total ?? 0m,
                ICBPER = detalle.icbper ?? 0m,
                GRAVADA = detalle.gravada ?? 0m,
                ISC = detalle.isc ?? 0m,
                IGV = detalle.igv ?? 0m,
                OTROS = detalle.otros ?? 0m,
                CARGO_X_ASIGNACION = detalle.cargoXAsignacion ?? 0,
                MONTO_CARGO_X_ASIG = detalle.montoCargoXAsig ?? 0m,
                EXONERADO = detalle.exonerado ?? 0m,
                INAFECTO = detalle.inafecto ?? 0m,
                EXPORTACION = detalle.exportacion ?? 0m,
                GRATUITAS = detalle.gratuitas ?? 0m
            });
        }

        return resumen;
    }

    private static CPE_BAJA MapearBajaLegacy(EnviarResumenBoletasRequest request, int tipoProceso, string rutaPfxNormalizada)
    {
        var baja = new CPE_BAJA
        {
            NRO_DOCUMENTO_EMPRESA = request.NRO_DOCUMENTO_EMPRESA?.Trim(),
            RAZON_SOCIAL = request.RAZON_SOCIAL?.Trim(),
            TIPO_DOCUMENTO = request.TIPO_DOCUMENTO?.Trim(),
            CODIGO = string.IsNullOrWhiteSpace(request.CODIGO) ? "RA" : request.CODIGO.Trim(),
            SERIE = ResolverSerieBaja(request),
            SECUENCIA = request.SECUENCIA?.Trim(),
            FECHA_REFERENCIA = request.FECHA_REFERENCIA?.Trim(),
            FECHA_BAJA = request.FECHA_DOCUMENTO?.Trim(),
            TIPO_PROCESO = tipoProceso,
            CONTRA_FIRMA = request.CONTRA_FIRMA?.Trim(),
            USUARIO_SOL_EMPRESA = request.USUARIO_SOL_EMPRESA?.Trim(),
            PASS_SOL_EMPRESA = request.PASS_SOL_EMPRESA?.Trim(),
            RUTA_PFX = rutaPfxNormalizada
        };

        foreach (var detalle in request.detalle ?? Enumerable.Empty<EnviarResumenBoletasDetalleRequest>())
        {
            var (serie, numero) = ResolverSerieNumeroBaja(detalle);

            baja.detalle.Add(new CPE_BAJA_DETALLE
            {
                ITEM = detalle.item,
                TIPO_COMPROBANTE = detalle.tipoComprobante?.Trim(),
                SERIE = serie,
                NUMERO = numero,
                DESCRIPCION = ResolverDescripcionBaja(detalle)
            });
        }

        return baja;
    }

    private static List<string> ValidarRequestFactura(EnviarFacturaRequest request)
    {
        var errores = new List<string>();

        if (!string.Equals((request.COD_TIPO_DOCUMENTO ?? string.Empty).Trim(), "01", StringComparison.Ordinal))
        {
            errores.Add("COD_TIPO_DOCUMENTO debe ser '01' para este endpoint.");
        }

        AgregarErrorSiVacio(errores, request.NRO_DOCUMENTO_EMPRESA, "NRO_DOCUMENTO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.TIPO_DOCUMENTO_EMPRESA, "TIPO_DOCUMENTO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.RAZON_SOCIAL_EMPRESA, "RAZON_SOCIAL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.CODIGO_UBIGEO_EMPRESA, "CODIGO_UBIGEO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.DIRECCION_EMPRESA, "DIRECCION_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.DEPARTAMENTO_EMPRESA, "DEPARTAMENTO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.PROVINCIA_EMPRESA, "PROVINCIA_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.DISTRITO_EMPRESA, "DISTRITO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.CODIGO_PAIS_EMPRESA, "CODIGO_PAIS_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.NRO_COMPROBANTE, "NRO_COMPROBANTE es requerido.");
        AgregarErrorSiVacio(errores, request.FECHA_DOCUMENTO, "FECHA_DOCUMENTO es requerido.");
        AgregarErrorSiVacio(errores, request.COD_MONEDA, "COD_MONEDA es requerido.");
        AgregarErrorSiVacio(errores, request.USUARIO_SOL_EMPRESA, "USUARIO_SOL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.PASS_SOL_EMPRESA, "PASS_SOL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.CONTRA_FIRMA, "CONTRA_FIRMA es requerido.");
        AgregarErrorSiVacio(errores, request.RUTA_PFX, "RUTA_PFX es requerido.");
        AgregarErrorSiVacio(errores, request.NRO_DOCUMENTO_CLIENTE, "NRO_DOCUMENTO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.TIPO_DOCUMENTO_CLIENTE, "TIPO_DOCUMENTO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.RAZON_SOCIAL_CLIENTE, "RAZON_SOCIAL_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.COD_UBIGEO_CLIENTE, "COD_UBIGEO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.DIRECCION_CLIENTE, "DIRECCION_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.DEPARTAMENTO_CLIENTE, "DEPARTAMENTO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.PROVINCIA_CLIENTE, "PROVINCIA_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.DISTRITO_CLIENTE, "DISTRITO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.COD_PAIS_CLIENTE, "COD_PAIS_CLIENTE es requerido.");

        if (string.Equals((request.TIPO_DOCUMENTO_CLIENTE ?? string.Empty).Trim(), "6", StringComparison.Ordinal) &&
            !EsRucPeruValido(request.NRO_DOCUMENTO_CLIENTE))
        {
            errores.Add("NRO_DOCUMENTO_CLIENTE debe ser un RUC valido.");
        }

        if (!EsFechaIsoValida(request.FECHA_DOCUMENTO))
        {
            errores.Add("FECHA_DOCUMENTO debe tener formato yyyy-MM-dd.");
        }

        if (!string.IsNullOrWhiteSpace(request.FECHA_VTO) && !EsFechaIsoValida(request.FECHA_VTO))
        {
            errores.Add("FECHA_VTO debe tener formato yyyy-MM-dd.");
        }

        if (request.detalle is null || request.detalle.Count == 0)
        {
            errores.Add("detalle es requerido y debe contener al menos un elemento.");
            return errores;
        }

        for (var i = 0; i < request.detalle.Count; i++)
        {
            var item = request.detalle[i];
            if (item is null)
            {
                errores.Add($"detalle[{i}] no puede ser null.");
                continue;
            }

            if (!item.item.HasValue || item.item <= 0)
            {
                errores.Add($"detalle[{i}].item es requerido y debe ser mayor a 0.");
            }

            if (!item.cantidad.HasValue || item.cantidad <= 0)
            {
                errores.Add($"detalle[{i}].cantidad es requerido y debe ser mayor a 0.");
            }

            if (!item.importe.HasValue || item.importe < 0)
            {
                errores.Add($"detalle[{i}].importe es requerido y debe ser mayor o igual a 0.");
            }

            if (!item.precio.HasValue || item.precio < 0)
            {
                errores.Add($"detalle[{i}].precio es requerido y debe ser mayor o igual a 0.");
            }

            AgregarErrorSiVacio(errores, item.descripcion, $"detalle[{i}].descripcion es requerido.");
            AgregarErrorSiVacio(errores, item.codTipoOperacion, $"detalle[{i}].codTipoOperacion es requerido.");
        }

        return errores;
    }

    private static List<string> ValidarRequestFacturaServicioOse(EnviarFacturaRequest request)
    {
        var errores = new List<string>();

        if (!string.Equals((request.COD_TIPO_DOCUMENTO ?? string.Empty).Trim(), "01", StringComparison.Ordinal))
        {
            errores.Add("COD_TIPO_DOCUMENTO debe ser '01' para este endpoint.");
        }

        AgregarErrorSiVacio(errores, request.NRO_DOCUMENTO_EMPRESA, "NRO_DOCUMENTO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.TIPO_DOCUMENTO_EMPRESA, "TIPO_DOCUMENTO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.RAZON_SOCIAL_EMPRESA, "RAZON_SOCIAL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.CODIGO_UBIGEO_EMPRESA, "CODIGO_UBIGEO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.DIRECCION_EMPRESA, "DIRECCION_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.DEPARTAMENTO_EMPRESA, "DEPARTAMENTO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.PROVINCIA_EMPRESA, "PROVINCIA_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.DISTRITO_EMPRESA, "DISTRITO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.CODIGO_PAIS_EMPRESA, "CODIGO_PAIS_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.NRO_COMPROBANTE, "NRO_COMPROBANTE es requerido.");
        AgregarErrorSiVacio(errores, request.FECHA_DOCUMENTO, "FECHA_DOCUMENTO es requerido.");
        AgregarErrorSiVacio(errores, request.COD_MONEDA, "COD_MONEDA es requerido.");
        AgregarErrorSiVacio(errores, request.USUARIO_SOL_EMPRESA, "USUARIO_SOL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.PASS_SOL_EMPRESA, "PASS_SOL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.CONTRA_FIRMA, "CONTRA_FIRMA es requerido.");
        AgregarErrorSiVacio(errores, request.RUTA_PFX, "RUTA_PFX es requerido.");
        AgregarErrorSiVacio(errores, request.NRO_DOCUMENTO_CLIENTE, "NRO_DOCUMENTO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.TIPO_DOCUMENTO_CLIENTE, "TIPO_DOCUMENTO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.RAZON_SOCIAL_CLIENTE, "RAZON_SOCIAL_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.DIRECCION_CLIENTE, "DIRECCION_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.COD_PAIS_CLIENTE, "COD_PAIS_CLIENTE es requerido.");

        if (string.Equals((request.TIPO_OPERACION ?? string.Empty).Trim(), "1001", StringComparison.Ordinal))
        {
            AgregarErrorSiVacio(errores, request.CUENTA_DETRACCION, "CUENTA_DETRACCION es requerida cuando TIPO_OPERACION es '1001'.");

            if ((request.MONTO_DETRACCION ?? 0m) <= 0m)
            {
                errores.Add("MONTO_DETRACCION debe ser mayor a 0 cuando TIPO_OPERACION es '1001'.");
            }
        }

        if (!EsFechaIsoValida(request.FECHA_DOCUMENTO))
        {
            errores.Add("FECHA_DOCUMENTO debe tener formato yyyy-MM-dd.");
        }

        if (!string.IsNullOrWhiteSpace(request.FECHA_VTO) && !EsFechaIsoValida(request.FECHA_VTO))
        {
            errores.Add("FECHA_VTO debe tener formato yyyy-MM-dd.");
        }

        if (request.detalle is null || request.detalle.Count == 0)
        {
            errores.Add("detalle es requerido y debe contener al menos un elemento.");
            return errores;
        }

        for (var i = 0; i < request.detalle.Count; i++)
        {
            var item = request.detalle[i];
            if (item is null)
            {
                errores.Add($"detalle[{i}] no puede ser null.");
                continue;
            }

            if (!item.item.HasValue || item.item <= 0)
            {
                errores.Add($"detalle[{i}].item es requerido y debe ser mayor a 0.");
            }

            if (!item.cantidad.HasValue || item.cantidad <= 0)
            {
                errores.Add($"detalle[{i}].cantidad es requerido y debe ser mayor a 0.");
            }

            if (!item.importe.HasValue || item.importe < 0)
            {
                errores.Add($"detalle[{i}].importe es requerido y debe ser mayor o igual a 0.");
            }

            if (!item.precio.HasValue || item.precio < 0)
            {
                errores.Add($"detalle[{i}].precio es requerido y debe ser mayor o igual a 0.");
            }

            AgregarErrorSiVacio(errores, item.descripcion, $"detalle[{i}].descripcion es requerido.");
            AgregarErrorSiVacio(errores, item.codTipoOperacion, $"detalle[{i}].codTipoOperacion es requerido.");
        }

        return errores;
    }

    private static List<string> ValidarRequestBoleta(EnviarFacturaRequest request)
    {
        var errores = new List<string>();

        if (!string.Equals((request.COD_TIPO_DOCUMENTO ?? string.Empty).Trim(), "03", StringComparison.Ordinal))
        {
            errores.Add("COD_TIPO_DOCUMENTO debe ser '03' para este endpoint.");
        }

        AgregarErrorSiVacio(errores, request.NRO_DOCUMENTO_EMPRESA, "NRO_DOCUMENTO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.TIPO_DOCUMENTO_EMPRESA, "TIPO_DOCUMENTO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.RAZON_SOCIAL_EMPRESA, "RAZON_SOCIAL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.CODIGO_UBIGEO_EMPRESA, "CODIGO_UBIGEO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.DIRECCION_EMPRESA, "DIRECCION_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.DEPARTAMENTO_EMPRESA, "DEPARTAMENTO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.PROVINCIA_EMPRESA, "PROVINCIA_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.DISTRITO_EMPRESA, "DISTRITO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.CODIGO_PAIS_EMPRESA, "CODIGO_PAIS_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.NRO_COMPROBANTE, "NRO_COMPROBANTE es requerido.");
        AgregarErrorSiVacio(errores, request.FECHA_DOCUMENTO, "FECHA_DOCUMENTO es requerido.");
        AgregarErrorSiVacio(errores, request.COD_MONEDA, "COD_MONEDA es requerido.");
        AgregarErrorSiVacio(errores, request.USUARIO_SOL_EMPRESA, "USUARIO_SOL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.PASS_SOL_EMPRESA, "PASS_SOL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.CONTRA_FIRMA, "CONTRA_FIRMA es requerido.");
        AgregarErrorSiVacio(errores, request.RUTA_PFX, "RUTA_PFX es requerido.");
        AgregarErrorSiVacio(errores, request.NRO_DOCUMENTO_CLIENTE, "NRO_DOCUMENTO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.TIPO_DOCUMENTO_CLIENTE, "TIPO_DOCUMENTO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.RAZON_SOCIAL_CLIENTE, "RAZON_SOCIAL_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.COD_UBIGEO_CLIENTE, "COD_UBIGEO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.DIRECCION_CLIENTE, "DIRECCION_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.DEPARTAMENTO_CLIENTE, "DEPARTAMENTO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.PROVINCIA_CLIENTE, "PROVINCIA_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.DISTRITO_CLIENTE, "DISTRITO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.COD_PAIS_CLIENTE, "COD_PAIS_CLIENTE es requerido.");

        if (!EsFechaIsoValida(request.FECHA_DOCUMENTO))
        {
            errores.Add("FECHA_DOCUMENTO debe tener formato yyyy-MM-dd.");
        }

        if (!string.IsNullOrWhiteSpace(request.FECHA_VTO) && !EsFechaIsoValida(request.FECHA_VTO))
        {
            errores.Add("FECHA_VTO debe tener formato yyyy-MM-dd.");
        }

        if (request.detalle is null || request.detalle.Count == 0)
        {
            errores.Add("detalle es requerido y debe contener al menos un elemento.");
            return errores;
        }

        for (var i = 0; i < request.detalle.Count; i++)
        {
            var item = request.detalle[i];
            if (item is null)
            {
                errores.Add($"detalle[{i}] no puede ser null.");
                continue;
            }

            if (!item.item.HasValue || item.item <= 0)
            {
                errores.Add($"detalle[{i}].item es requerido y debe ser mayor a 0.");
            }

            if (!item.cantidad.HasValue || item.cantidad <= 0)
            {
                errores.Add($"detalle[{i}].cantidad es requerido y debe ser mayor a 0.");
            }

            if (!item.importe.HasValue || item.importe < 0)
            {
                errores.Add($"detalle[{i}].importe es requerido y debe ser mayor o igual a 0.");
            }

            if (!item.precio.HasValue || item.precio < 0)
            {
                errores.Add($"detalle[{i}].precio es requerido y debe ser mayor o igual a 0.");
            }

            AgregarErrorSiVacio(errores, item.descripcion, $"detalle[{i}].descripcion es requerido.");
            AgregarErrorSiVacio(errores, item.codTipoOperacion, $"detalle[{i}].codTipoOperacion es requerido.");
        }

        return errores;
    }

    private static List<string> ValidarRequestNotaCredito(EnviarFacturaRequest request)
    {
        var errores = new List<string>();

        if (!string.Equals((request.COD_TIPO_DOCUMENTO ?? string.Empty).Trim(), "07", StringComparison.Ordinal))
        {
            errores.Add("COD_TIPO_DOCUMENTO debe ser '07' para este endpoint.");
        }

        AgregarErrorSiVacio(errores, request.NRO_DOCUMENTO_EMPRESA, "NRO_DOCUMENTO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.TIPO_DOCUMENTO_EMPRESA, "TIPO_DOCUMENTO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.RAZON_SOCIAL_EMPRESA, "RAZON_SOCIAL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.CODIGO_UBIGEO_EMPRESA, "CODIGO_UBIGEO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.DIRECCION_EMPRESA, "DIRECCION_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.DEPARTAMENTO_EMPRESA, "DEPARTAMENTO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.PROVINCIA_EMPRESA, "PROVINCIA_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.DISTRITO_EMPRESA, "DISTRITO_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.CODIGO_PAIS_EMPRESA, "CODIGO_PAIS_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.NRO_COMPROBANTE, "NRO_COMPROBANTE es requerido.");
        AgregarErrorSiVacio(errores, request.FECHA_DOCUMENTO, "FECHA_DOCUMENTO es requerido.");
        AgregarErrorSiVacio(errores, request.COD_MONEDA, "COD_MONEDA es requerido.");
        AgregarErrorSiVacio(errores, request.USUARIO_SOL_EMPRESA, "USUARIO_SOL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.PASS_SOL_EMPRESA, "PASS_SOL_EMPRESA es requerido.");
        AgregarErrorSiVacio(errores, request.CONTRA_FIRMA, "CONTRA_FIRMA es requerido.");
        AgregarErrorSiVacio(errores, request.RUTA_PFX, "RUTA_PFX es requerido.");
        AgregarErrorSiVacio(errores, request.NRO_DOCUMENTO_CLIENTE, "NRO_DOCUMENTO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.TIPO_DOCUMENTO_CLIENTE, "TIPO_DOCUMENTO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.RAZON_SOCIAL_CLIENTE, "RAZON_SOCIAL_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.COD_UBIGEO_CLIENTE, "COD_UBIGEO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.DIRECCION_CLIENTE, "DIRECCION_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.DEPARTAMENTO_CLIENTE, "DEPARTAMENTO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.PROVINCIA_CLIENTE, "PROVINCIA_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.DISTRITO_CLIENTE, "DISTRITO_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.COD_PAIS_CLIENTE, "COD_PAIS_CLIENTE es requerido.");
        AgregarErrorSiVacio(errores, request.TIPO_COMPROBANTE_MODIFICA, "TIPO_COMPROBANTE_MODIFICA es requerido.");
        AgregarErrorSiVacio(errores, request.NRO_DOCUMENTO_MODIFICA, "NRO_DOCUMENTO_MODIFICA es requerido.");
        AgregarErrorSiVacio(errores, request.COD_TIPO_MOTIVO, "COD_TIPO_MOTIVO es requerido.");
        AgregarErrorSiVacio(errores, request.DESCRIPCION_MOTIVO, "DESCRIPCION_MOTIVO es requerido.");

        if (!EsFechaIsoValida(request.FECHA_DOCUMENTO))
        {
            errores.Add("FECHA_DOCUMENTO debe tener formato yyyy-MM-dd.");
        }

        if (!string.IsNullOrWhiteSpace(request.FECHA_VTO) && !EsFechaIsoValida(request.FECHA_VTO))
        {
            errores.Add("FECHA_VTO debe tener formato yyyy-MM-dd.");
        }

        if (request.detalle is null || request.detalle.Count == 0)
        {
            errores.Add("detalle es requerido y debe contener al menos un elemento.");
            return errores;
        }

        for (var i = 0; i < request.detalle.Count; i++)
        {
            var item = request.detalle[i];
            if (item is null)
            {
                errores.Add($"detalle[{i}] no puede ser null.");
                continue;
            }

            if (!item.item.HasValue || item.item <= 0)
            {
                errores.Add($"detalle[{i}].item es requerido y debe ser mayor a 0.");
            }

            if (!item.cantidad.HasValue || item.cantidad <= 0)
            {
                errores.Add($"detalle[{i}].cantidad es requerido y debe ser mayor a 0.");
            }

            if (!item.importe.HasValue || item.importe < 0)
            {
                errores.Add($"detalle[{i}].importe es requerido y debe ser mayor o igual a 0.");
            }

            if (!item.precio.HasValue || item.precio < 0)
            {
                errores.Add($"detalle[{i}].precio es requerido y debe ser mayor o igual a 0.");
            }

            AgregarErrorSiVacio(errores, item.descripcion, $"detalle[{i}].descripcion es requerido.");
            AgregarErrorSiVacio(errores, item.codigoSunat, $"detalle[{i}].codigoSunat es requerido.");
            AgregarErrorSiVacio(errores, item.codTipoOperacion, $"detalle[{i}].codTipoOperacion es requerido.");
        }

        return errores;
    }

    private static string NormalizarHoraRegistro(string? horaRegistro)
    {
        var ahora = ObtenerAhoraCpe().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(horaRegistro))
        {
            return ahora;
        }

        var raw = horaRegistro.Trim();
        if (raw == "0" || raw == "00:00" || raw == "00:00:00" || raw == "0:0:0")
        {
            return ahora;
        }

        if (TryParseHoraSimple(raw, out var horaSimple))
        {
            return horaSimple;
        }

        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsedOffset) ||
            DateTimeOffset.TryParse(raw, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out parsedOffset))
        {
            var horaLocal = ConvertirACpe(parsedOffset);
            if (horaLocal.TimeOfDay == TimeSpan.Zero)
            {
                return ahora;
            }

            return horaLocal.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ||
            DateTime.TryParse(raw, CultureInfo.CurrentCulture, DateTimeStyles.None, out parsed))
        {
            if (parsed.TimeOfDay == TimeSpan.Zero)
            {
                return ahora;
            }

            return parsed.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        return raw;
    }

    private static string ResolverHoraRegistroDesdeNota(DateTime? notaFechaPago, DateTime? notaFecha)
    {
        var fuente = notaFechaPago ?? notaFecha;
        if (!fuente.HasValue)
        {
            return ObtenerAhoraCpe().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        var valor = fuente.Value;
        if (valor.Kind == DateTimeKind.Unspecified)
        {
            return valor.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        // Preserva offset (por ejemplo Z) para convertir correctamente a hora CPE (Lima).
        return new DateTimeOffset(valor).ToString("o", CultureInfo.InvariantCulture);
    }

    private static bool TryParseHoraSimple(string valor, out string horaNormalizada)
    {
        horaNormalizada = string.Empty;
        var formatos = new[] { "H:m", "H:m:s", "HH:mm", "HH:mm:ss" };

        if (DateTime.TryParseExact(valor, formatos, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ||
            DateTime.TryParseExact(valor, formatos, CultureInfo.CurrentCulture, DateTimeStyles.None, out parsed))
        {
            horaNormalizada = parsed.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            return true;
        }

        return false;
    }

    private static DateTime ObtenerAhoraCpe()
    {
        return ConvertirACpe(DateTimeOffset.UtcNow);
    }

    private static void AplicarFechaActualNotaCredito(EnviarFacturaRequest request)
    {
        var ahora = ObtenerAhoraCpe();
        var fechaActual = ahora.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        request.FECHA_DOCUMENTO = fechaActual;
        request.FECHA_VTO = fechaActual;
        request.HORA_REGISTRO = ahora.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
    }

    private static DateTime ConvertirACpe(DateTimeOffset valor)
    {
        return TimeZoneInfo.ConvertTime(valor, ResolverZonaHorariaCpe()).DateTime;
    }

    private static TimeZoneInfo ResolverZonaHorariaCpe()
    {
        var zonas = new[] { "SA Pacific Standard Time", "America/Lima" };
        foreach (var zonaId in zonas)
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(zonaId);
            }
            catch
            {
                // Continuar con siguiente zona.
            }
        }

        return TimeZoneInfo.Local;
    }

    private static EnviarFacturaRequest NormalizarRequestFactura(EnviarFacturaRequest request)
    {
        request.COD_TIPO_DOCUMENTO = "01";
        request.TIPO_OPERACION = string.IsNullOrWhiteSpace(request.TIPO_OPERACION) ? "0101" : request.TIPO_OPERACION.Trim();
        request.COD_MONEDA = string.IsNullOrWhiteSpace(request.COD_MONEDA) ? "PEN" : request.COD_MONEDA.Trim().ToUpperInvariant();
        request.TIPO_DOCUMENTO_EMPRESA = string.IsNullOrWhiteSpace(request.TIPO_DOCUMENTO_EMPRESA) ? "6" : request.TIPO_DOCUMENTO_EMPRESA.Trim();
        request.CODIGO_PAIS_EMPRESA = string.IsNullOrWhiteSpace(request.CODIGO_PAIS_EMPRESA) ? "PE" : request.CODIGO_PAIS_EMPRESA.Trim().ToUpperInvariant();
        request.COD_PAIS_CLIENTE = string.IsNullOrWhiteSpace(request.COD_PAIS_CLIENTE) ? "PE" : request.COD_PAIS_CLIENTE.Trim().ToUpperInvariant();
        request.CODIGO_ANEXO = string.IsNullOrWhiteSpace(request.CODIGO_ANEXO) ? "0000" : request.CODIGO_ANEXO.Trim();
        request.NOMBRE_COMERCIAL_EMPRESA = string.IsNullOrWhiteSpace(request.NOMBRE_COMERCIAL_EMPRESA)
            ? request.RAZON_SOCIAL_EMPRESA?.Trim()
            : request.NOMBRE_COMERCIAL_EMPRESA.Trim();
        request.CONTACTO_EMPRESA = request.CONTACTO_EMPRESA?.Trim() ?? string.Empty;
        request.HORA_REGISTRO = NormalizarHoraRegistro(request.HORA_REGISTRO);
        request.FORMA_PAGO = NormalizarFormaPago(request.FORMA_PAGO);
        request.FECHA_VTO = string.IsNullOrWhiteSpace(request.FECHA_VTO)
            ? request.FECHA_DOCUMENTO?.Trim()
            : request.FECHA_VTO.Trim();
        request.TIPO_DOCUMENTO_CLIENTE = InferirTipoDocumentoCliente(request.TIPO_DOCUMENTO_CLIENTE, request.NRO_DOCUMENTO_CLIENTE);
        request.CIUDAD_CLIENTE = string.IsNullOrWhiteSpace(request.CIUDAD_CLIENTE)
            ? request.PROVINCIA_CLIENTE?.Trim()
            : request.CIUDAD_CLIENTE.Trim();
        request.TOTAL_LETRAS ??= string.Empty;
        request.GLOSA ??= string.Empty;
        request.NRO_GUIA_REMISION ??= string.Empty;
        request.FECHA_GUIA_REMISION ??= string.Empty;
        request.COD_GUIA_REMISION = string.IsNullOrWhiteSpace(request.COD_GUIA_REMISION) ? "09" : request.COD_GUIA_REMISION.Trim();
        request.NRO_OTR_COMPROBANTE ??= string.Empty;
        request.COD_OTR_COMPROBANTE ??= string.Empty;
        request.CUENTA_DETRACCION ??= string.Empty;
        request.MONTO_DETRACCION ??= 0m;
        request.PORCENTAJE_DES ??= 0m;

        request.detalle ??= new List<EnviarFacturaDetalleRequest>();
        for (var i = 0; i < request.detalle.Count; i++)
        {
            request.detalle[i] = NormalizarDetalleFactura(request.detalle[i], i + 1);
        }

        request.POR_IGV ??= PorcentajeIgvDefault;
        request.TOTAL_ISC ??= request.detalle.Sum(x => x.isc ?? 0m);
        request.TOTAL_ICBPER ??= request.detalle.Sum(x => Convert.ToDecimal(x.impuestoIcbper ?? 0d));
        request.TOTAL_OTR_IMP ??= 0m;
        request.TOTAL_GRATUITAS ??= 0m;
        request.TOTAL_DESCUENTO ??= request.detalle.Sum(x => x.descuento ?? 0m);

        var totalBrutoDetalle = request.detalle.Sum(x => x.importe ?? 0m);
        request.TOTAL ??= totalBrutoDetalle + (request.TOTAL_ICBPER ?? 0m);

        AplicarCalculoTributarioParaEnvio(request);

        return request;
    }

    private static void NormalizarFacturaServicioOse(EnviarFacturaRequest request)
    {
        request.COD_TIPO_DOCUMENTO = "01";
        request.COD_PAIS_CLIENTE = string.IsNullOrWhiteSpace(request.COD_PAIS_CLIENTE)
            ? "PE"
            : request.COD_PAIS_CLIENTE.Trim().ToUpperInvariant();
        request.COD_UBIGEO_CLIENTE ??= string.Empty;
        request.DEPARTAMENTO_CLIENTE ??= string.Empty;
        request.PROVINCIA_CLIENTE ??= string.Empty;
        request.DISTRITO_CLIENTE ??= string.Empty;
        request.CIUDAD_CLIENTE = string.IsNullOrWhiteSpace(request.CIUDAD_CLIENTE)
            ? request.DEPARTAMENTO_EMPRESA?.Trim() ?? string.Empty
            : request.CIUDAD_CLIENTE.Trim();

        if (string.IsNullOrWhiteSpace(request.TIPO_OPERACION))
        {
            request.TIPO_OPERACION = EsClienteDxn(request) || TieneDetraccion(request) ? "1001" : "0101";
        }

        request.detalle ??= new List<EnviarFacturaDetalleRequest>();
        for (var i = 0; i < request.detalle.Count; i++)
        {
            var item = request.detalle[i] ?? new EnviarFacturaDetalleRequest();
            item.item ??= i + 1;
            item.unidadMedida = "ZZ";
            item.precioTipoCodigo = string.IsNullOrWhiteSpace(item.precioTipoCodigo) ? "01" : item.precioTipoCodigo.Trim();
            item.codTipoOperacion = string.IsNullOrWhiteSpace(item.codTipoOperacion) ? "10" : item.codTipoOperacion.Trim();
            item.codigo = string.IsNullOrWhiteSpace(item.codigo) ? $"SERV{i + 1}" : item.codigo.Trim();
            item.codigoSunat = string.IsNullOrWhiteSpace(item.codigoSunat) ? "80161701" : item.codigoSunat.Trim();
            item.cantidad ??= 1m;

            if (!item.importe.HasValue && item.precio.HasValue)
            {
                item.importe = item.precio.Value * item.cantidad.Value;
            }

            if (!item.precio.HasValue && item.importe.HasValue && item.cantidad > 0)
            {
                item.precio = item.importe.Value / item.cantidad.Value;
            }

            request.detalle[i] = item;
        }
    }

    private static void NormalizarNotaCreditoServicioOse(EnviarFacturaRequest request)
    {
        request.COD_TIPO_DOCUMENTO = "07";
        request.COD_PAIS_CLIENTE = string.IsNullOrWhiteSpace(request.COD_PAIS_CLIENTE)
            ? "PE"
            : request.COD_PAIS_CLIENTE.Trim().ToUpperInvariant();
        request.COD_UBIGEO_CLIENTE ??= string.Empty;
        request.DEPARTAMENTO_CLIENTE ??= string.Empty;
        request.PROVINCIA_CLIENTE ??= string.Empty;
        request.DISTRITO_CLIENTE ??= string.Empty;
        request.CIUDAD_CLIENTE = string.IsNullOrWhiteSpace(request.CIUDAD_CLIENTE)
            ? request.DEPARTAMENTO_EMPRESA?.Trim() ?? string.Empty
            : request.CIUDAD_CLIENTE.Trim();

        if (string.IsNullOrWhiteSpace(request.TIPO_OPERACION))
        {
            request.TIPO_OPERACION = EsClienteDxn(request) || TieneDetraccion(request) ? "1001" : "0101";
        }

        request.detalle ??= new List<EnviarFacturaDetalleRequest>();
        for (var i = 0; i < request.detalle.Count; i++)
        {
            var item = request.detalle[i] ?? new EnviarFacturaDetalleRequest();
            item.item ??= i + 1;
            item.unidadMedida = "ZZ";
            item.precioTipoCodigo = string.IsNullOrWhiteSpace(item.precioTipoCodigo) ? "01" : item.precioTipoCodigo.Trim();
            item.codTipoOperacion = string.IsNullOrWhiteSpace(item.codTipoOperacion) ? "10" : item.codTipoOperacion.Trim();
            item.codigo = string.IsNullOrWhiteSpace(item.codigo) ? $"SERV{i + 1}" : item.codigo.Trim();
            item.codigoSunat = string.IsNullOrWhiteSpace(item.codigoSunat) ? "80161701" : item.codigoSunat.Trim();
            item.cantidad ??= 1m;

            if (!item.importe.HasValue && item.precio.HasValue)
            {
                item.importe = item.precio.Value * item.cantidad.Value;
            }

            if (!item.precio.HasValue && item.importe.HasValue && item.cantidad > 0)
            {
                item.precio = item.importe.Value / item.cantidad.Value;
            }

            request.detalle[i] = item;
        }
    }

    private static bool TieneDetraccion(EnviarFacturaRequest request)
    {
        return !string.IsNullOrWhiteSpace(request.CUENTA_DETRACCION)
            || (request.MONTO_DETRACCION ?? 0m) > 0
            || (request.PORCENTAJE_DES ?? 0m) > 0;
    }

    private static bool EsClienteDxn(EnviarFacturaRequest request)
    {
        return (request.NRO_DOCUMENTO_CLIENTE ?? string.Empty).Contains("20522109178", StringComparison.Ordinal);
    }

    private static EnviarFacturaRequest NormalizarRequestBoleta(EnviarFacturaRequest request)
    {
        request.COD_TIPO_DOCUMENTO = "03";
        request.TIPO_OPERACION = string.IsNullOrWhiteSpace(request.TIPO_OPERACION) ? "0101" : request.TIPO_OPERACION.Trim();
        request.COD_MONEDA = string.IsNullOrWhiteSpace(request.COD_MONEDA) ? "PEN" : request.COD_MONEDA.Trim().ToUpperInvariant();
        request.TIPO_DOCUMENTO_EMPRESA = string.IsNullOrWhiteSpace(request.TIPO_DOCUMENTO_EMPRESA) ? "6" : request.TIPO_DOCUMENTO_EMPRESA.Trim();
        request.CODIGO_PAIS_EMPRESA = string.IsNullOrWhiteSpace(request.CODIGO_PAIS_EMPRESA) ? "PE" : request.CODIGO_PAIS_EMPRESA.Trim().ToUpperInvariant();
        request.COD_PAIS_CLIENTE = string.IsNullOrWhiteSpace(request.COD_PAIS_CLIENTE) ? "PE" : request.COD_PAIS_CLIENTE.Trim().ToUpperInvariant();
        request.CODIGO_ANEXO = string.IsNullOrWhiteSpace(request.CODIGO_ANEXO) ? "0000" : request.CODIGO_ANEXO.Trim();
        request.NOMBRE_COMERCIAL_EMPRESA = string.IsNullOrWhiteSpace(request.NOMBRE_COMERCIAL_EMPRESA)
            ? request.RAZON_SOCIAL_EMPRESA?.Trim()
            : request.NOMBRE_COMERCIAL_EMPRESA.Trim();
        request.CONTACTO_EMPRESA = request.CONTACTO_EMPRESA?.Trim() ?? string.Empty;
        request.HORA_REGISTRO = NormalizarHoraRegistro(request.HORA_REGISTRO);
        request.FORMA_PAGO = NormalizarFormaPago(request.FORMA_PAGO);
        request.FECHA_VTO = string.IsNullOrWhiteSpace(request.FECHA_VTO)
            ? request.FECHA_DOCUMENTO?.Trim()
            : request.FECHA_VTO.Trim();
        request.CIUDAD_CLIENTE = string.IsNullOrWhiteSpace(request.CIUDAD_CLIENTE)
            ? request.PROVINCIA_CLIENTE?.Trim()
            : request.CIUDAD_CLIENTE.Trim();
        request.TOTAL_LETRAS ??= string.Empty;
        request.GLOSA ??= string.Empty;
        request.NRO_GUIA_REMISION ??= string.Empty;
        request.FECHA_GUIA_REMISION ??= string.Empty;
        request.COD_GUIA_REMISION = string.IsNullOrWhiteSpace(request.COD_GUIA_REMISION) ? "09" : request.COD_GUIA_REMISION.Trim();
        request.NRO_OTR_COMPROBANTE ??= string.Empty;
        request.COD_OTR_COMPROBANTE ??= string.Empty;
        request.CUENTA_DETRACCION ??= string.Empty;
        request.MONTO_DETRACCION ??= 0m;
        request.PORCENTAJE_DES ??= 0m;

        request.detalle ??= new List<EnviarFacturaDetalleRequest>();
        for (var i = 0; i < request.detalle.Count; i++)
        {
            request.detalle[i] = NormalizarDetalleFactura(request.detalle[i], i + 1);
        }

        request.POR_IGV ??= PorcentajeIgvDefault;
        request.TOTAL_ISC ??= request.detalle.Sum(x => x.isc ?? 0m);
        request.TOTAL_ICBPER ??= request.detalle.Sum(x => Convert.ToDecimal(x.impuestoIcbper ?? 0d));
        request.TOTAL_OTR_IMP ??= 0m;
        request.TOTAL_GRATUITAS ??= 0m;
        request.TOTAL_DESCUENTO ??= request.detalle.Sum(x => x.descuento ?? 0m);

        var totalBrutoDetalle = request.detalle.Sum(x => x.importe ?? 0m);
        request.TOTAL ??= totalBrutoDetalle + (request.TOTAL_ICBPER ?? 0m);

        AplicarCalculoTributarioParaEnvio(request);

        var nroDocCliente = (request.NRO_DOCUMENTO_CLIENTE ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(nroDocCliente))
        {
            nroDocCliente = "00000000";
        }

        request.NRO_DOCUMENTO_CLIENTE = nroDocCliente;
        request.TIPO_DOCUMENTO_CLIENTE = InferirTipoDocumentoCliente(request.TIPO_DOCUMENTO_CLIENTE, nroDocCliente);
        if (string.IsNullOrWhiteSpace(request.TIPO_DOCUMENTO_CLIENTE))
        {
            request.TIPO_DOCUMENTO_CLIENTE = "1";
        }

        request.RAZON_SOCIAL_CLIENTE = string.IsNullOrWhiteSpace(request.RAZON_SOCIAL_CLIENTE)
            ? "VARIOS"
            : request.RAZON_SOCIAL_CLIENTE.Trim();

        return request;
    }

    private static EnviarFacturaRequest NormalizarRequestNotaCredito(EnviarFacturaRequest request)
    {
        request.COD_TIPO_DOCUMENTO = "07";
        request.TIPO_OPERACION = string.IsNullOrWhiteSpace(request.TIPO_OPERACION) ? "0101" : request.TIPO_OPERACION.Trim();
        request.COD_MONEDA = string.IsNullOrWhiteSpace(request.COD_MONEDA) ? "PEN" : request.COD_MONEDA.Trim().ToUpperInvariant();
        request.TIPO_DOCUMENTO_EMPRESA = string.IsNullOrWhiteSpace(request.TIPO_DOCUMENTO_EMPRESA) ? "6" : request.TIPO_DOCUMENTO_EMPRESA.Trim();
        request.CODIGO_PAIS_EMPRESA = string.IsNullOrWhiteSpace(request.CODIGO_PAIS_EMPRESA) ? "PE" : request.CODIGO_PAIS_EMPRESA.Trim().ToUpperInvariant();
        request.COD_PAIS_CLIENTE = string.IsNullOrWhiteSpace(request.COD_PAIS_CLIENTE) ? "PE" : request.COD_PAIS_CLIENTE.Trim().ToUpperInvariant();
        request.CODIGO_ANEXO = string.IsNullOrWhiteSpace(request.CODIGO_ANEXO) ? "0000" : request.CODIGO_ANEXO.Trim();
        request.NOMBRE_COMERCIAL_EMPRESA = string.IsNullOrWhiteSpace(request.NOMBRE_COMERCIAL_EMPRESA)
            ? request.RAZON_SOCIAL_EMPRESA?.Trim()
            : request.NOMBRE_COMERCIAL_EMPRESA.Trim();
        request.CONTACTO_EMPRESA = request.CONTACTO_EMPRESA?.Trim() ?? string.Empty;
        request.HORA_REGISTRO = NormalizarHoraRegistro(request.HORA_REGISTRO);
        request.FORMA_PAGO = NormalizarFormaPago(request.FORMA_PAGO);
        request.FECHA_VTO = string.IsNullOrWhiteSpace(request.FECHA_VTO)
            ? request.FECHA_DOCUMENTO?.Trim()
            : request.FECHA_VTO.Trim();
        request.TIPO_DOCUMENTO_CLIENTE = InferirTipoDocumentoCliente(request.TIPO_DOCUMENTO_CLIENTE, request.NRO_DOCUMENTO_CLIENTE);
        request.CIUDAD_CLIENTE = string.IsNullOrWhiteSpace(request.CIUDAD_CLIENTE)
            ? request.PROVINCIA_CLIENTE?.Trim()
            : request.CIUDAD_CLIENTE.Trim();
        request.TIPO_COMPROBANTE_MODIFICA = (request.TIPO_COMPROBANTE_MODIFICA ?? string.Empty).Trim();
        request.NRO_DOCUMENTO_MODIFICA = (request.NRO_DOCUMENTO_MODIFICA ?? string.Empty).Trim();
        request.COD_TIPO_MOTIVO = (request.COD_TIPO_MOTIVO ?? string.Empty).Trim();
        request.DESCRIPCION_MOTIVO = (request.DESCRIPCION_MOTIVO ?? string.Empty).Trim();
        request.TOTAL_LETRAS ??= string.Empty;
        request.GLOSA ??= string.Empty;
        request.NRO_GUIA_REMISION ??= string.Empty;
        request.FECHA_GUIA_REMISION ??= string.Empty;
        request.COD_GUIA_REMISION = string.IsNullOrWhiteSpace(request.COD_GUIA_REMISION) ? "09" : request.COD_GUIA_REMISION.Trim();
        request.NRO_OTR_COMPROBANTE ??= string.Empty;
        request.COD_OTR_COMPROBANTE ??= string.Empty;
        request.CUENTA_DETRACCION ??= string.Empty;
        request.MONTO_DETRACCION ??= 0m;
        request.PORCENTAJE_DES ??= 0m;

        request.detalle ??= new List<EnviarFacturaDetalleRequest>();
        for (var i = 0; i < request.detalle.Count; i++)
        {
            request.detalle[i] = NormalizarDetalleFactura(request.detalle[i], i + 1);
        }

        request.POR_IGV ??= PorcentajeIgvDefault;
        request.TOTAL_ISC ??= request.detalle.Sum(x => x.isc ?? 0m);
        request.TOTAL_ICBPER ??= request.detalle.Sum(x => Convert.ToDecimal(x.impuestoIcbper ?? 0d));
        request.TOTAL_OTR_IMP ??= 0m;
        request.TOTAL_GRATUITAS ??= 0m;
        request.TOTAL_DESCUENTO ??= request.detalle.Sum(x => x.descuento ?? 0m);

        var totalBrutoDetalle = request.detalle.Sum(x => x.importe ?? 0m);
        request.TOTAL ??= totalBrutoDetalle + (request.TOTAL_ICBPER ?? 0m);

        AplicarCalculoTributarioParaEnvio(request);

        return request;
    }

    private static List<string> AplicarCodigoSunatFallback(EnviarFacturaRequest request, string codigoFallback)
    {
        var itemsSinCodigo = new List<string>();

        if (request.detalle is null || request.detalle.Count == 0)
        {
            return itemsSinCodigo;
        }

        for (var i = 0; i < request.detalle.Count; i++)
        {
            var item = request.detalle[i];
            if (item is null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(item.codigoSunat))
            {
                continue;
            }

            item.codigoSunat = codigoFallback;
            var etiqueta = string.IsNullOrWhiteSpace(item.descripcion)
                ? $"item {i + 1}"
                : $"{i + 1} - {item.descripcion.Trim()}";
            itemsSinCodigo.Add(etiqueta);
        }

        return itemsSinCodigo;
    }

    private static EnviarFacturaDetalleRequest NormalizarDetalleFactura(EnviarFacturaDetalleRequest? item, int itemIndex)
    {
        item ??= new EnviarFacturaDetalleRequest();
        item.item ??= itemIndex;
        item.unidadMedida = NormalizarUnidadMedidaSunat(item.unidadMedida, null);
        item.precioTipoCodigo = string.IsNullOrWhiteSpace(item.precioTipoCodigo) ? "01" : item.precioTipoCodigo.Trim();
        item.codTipoOperacion = string.IsNullOrWhiteSpace(item.codTipoOperacion) ? "10" : item.codTipoOperacion.Trim();
        item.codigo = string.IsNullOrWhiteSpace(item.codigo) ? $"ITEM{item.item}" : item.codigo.Trim();
        item.codigoSunat = item.codigoSunat?.Trim();
        item.descripcion = item.descripcion?.Trim();
        item.cantidad ??= 0m;
        item.igv ??= 0m;
        item.isc ??= 0m;
        item.descuento ??= 0m;
        item.impuestoIcbper ??= 0d;
        item.cantidadBolsas ??= 0;
        item.sunatIcbper ??= 0d;
        item.tipoIsc = string.IsNullOrWhiteSpace(item.tipoIsc) ? string.Empty : item.tipoIsc.Trim();
        item.biIsc ??= 0m;
        item.porIsc ??= 0m;

        if (!item.importe.HasValue && item.cantidad > 0 && item.precio.HasValue)
        {
            item.importe = item.cantidad.Value * item.precio.Value;
        }

        if (!item.importe.HasValue && item.cantidad > 0 && item.precioSinImpuesto.HasValue)
        {
            item.importe = item.cantidad.Value * item.precioSinImpuesto.Value;
        }

        if (!item.precio.HasValue && item.importe.HasValue && item.cantidad > 0)
        {
            item.precio = item.importe.Value / item.cantidad.Value;
        }

        item.subTotal ??= item.importe ?? 0m;
        item.biIsc ??= item.importe ?? 0m;

        return item;
    }

    private static CPE MapearFacturaLegacy(EnviarFacturaRequest request, int tipoProceso, string rutaPfxNormalizada)
    {
        return MapearComprobanteVentaLegacy(request, tipoProceso, rutaPfxNormalizada, "01");
    }

    private static CPE MapearBoletaLegacy(EnviarFacturaRequest request, int tipoProceso, string rutaPfxNormalizada)
    {
        return MapearComprobanteVentaLegacy(request, tipoProceso, rutaPfxNormalizada, "03");
    }

    private static CPE MapearComprobanteVentaLegacy(
        EnviarFacturaRequest request,
        int tipoProceso,
        string rutaPfxNormalizada,
        string codigoTipoDocumento)
    {
        var comprobante = new CPE
        {
            TIPO_OPERACION = request.TIPO_OPERACION?.Trim(),
            HORA_REGISTRO = request.HORA_REGISTRO?.Trim(),
            TOTAL_GRAVADAS = request.TOTAL_GRAVADAS ?? 0m,
            TOTAL_INAFECTA = request.TOTAL_INAFECTA ?? 0m,
            TOTAL_EXONERADAS = request.TOTAL_EXONERADAS ?? 0m,
            TOTAL_GRATUITAS = request.TOTAL_GRATUITAS ?? 0m,
            TOTAL_DESCUENTO = request.TOTAL_DESCUENTO ?? 0m,
            SUB_TOTAL = request.SUB_TOTAL ?? 0m,
            POR_IGV = request.POR_IGV ?? 18m,
            TOTAL_IGV = request.TOTAL_IGV ?? 0m,
            TOTAL_ISC = request.TOTAL_ISC ?? 0m,
            TOTAL_EXPORTACION = request.TOTAL_EXPORTACION ?? 0m,
            TOTAL_OTR_IMP = request.TOTAL_OTR_IMP ?? 0m,
            TOTAL_ICBPER = request.TOTAL_ICBPER ?? 0m,
            TOTAL = request.TOTAL ?? 0m,
            TOTAL_LETRAS = request.TOTAL_LETRAS?.Trim() ?? string.Empty,
            NRO_GUIA_REMISION = request.NRO_GUIA_REMISION?.Trim() ?? string.Empty,
            FECHA_GUIA_REMISION = request.FECHA_GUIA_REMISION?.Trim() ?? string.Empty,
            COD_GUIA_REMISION = request.COD_GUIA_REMISION?.Trim() ?? string.Empty,
            NRO_OTR_COMPROBANTE = request.NRO_OTR_COMPROBANTE?.Trim() ?? string.Empty,
            COD_OTR_COMPROBANTE = request.COD_OTR_COMPROBANTE?.Trim() ?? string.Empty,
            NRO_COMPROBANTE = request.NRO_COMPROBANTE?.Trim(),
            FECHA_DOCUMENTO = request.FECHA_DOCUMENTO?.Trim(),
            COD_TIPO_DOCUMENTO = codigoTipoDocumento,
            COD_MONEDA = request.COD_MONEDA?.Trim(),
            NRO_DOCUMENTO_CLIENTE = request.NRO_DOCUMENTO_CLIENTE?.Trim(),
            RAZON_SOCIAL_CLIENTE = request.RAZON_SOCIAL_CLIENTE?.Trim(),
            TIPO_DOCUMENTO_CLIENTE = request.TIPO_DOCUMENTO_CLIENTE?.Trim(),
            DIRECCION_CLIENTE = request.DIRECCION_CLIENTE?.Trim(),
            CIUDAD_CLIENTE = request.CIUDAD_CLIENTE?.Trim(),
            COD_PAIS_CLIENTE = request.COD_PAIS_CLIENTE?.Trim(),
            COD_UBIGEO_CLIENTE = request.COD_UBIGEO_CLIENTE?.Trim(),
            DEPARTAMENTO_CLIENTE = request.DEPARTAMENTO_CLIENTE?.Trim(),
            PROVINCIA_CLIENTE = request.PROVINCIA_CLIENTE?.Trim(),
            DISTRITO_CLIENTE = request.DISTRITO_CLIENTE?.Trim(),
            NRO_DOCUMENTO_EMPRESA = request.NRO_DOCUMENTO_EMPRESA?.Trim(),
            TIPO_DOCUMENTO_EMPRESA = request.TIPO_DOCUMENTO_EMPRESA?.Trim(),
            NOMBRE_COMERCIAL_EMPRESA = request.NOMBRE_COMERCIAL_EMPRESA?.Trim(),
            CODIGO_UBIGEO_EMPRESA = request.CODIGO_UBIGEO_EMPRESA?.Trim(),
            DIRECCION_EMPRESA = request.DIRECCION_EMPRESA?.Trim(),
            CONTACTO_EMPRESA = request.CONTACTO_EMPRESA?.Trim(),
            DEPARTAMENTO_EMPRESA = request.DEPARTAMENTO_EMPRESA?.Trim(),
            PROVINCIA_EMPRESA = request.PROVINCIA_EMPRESA?.Trim(),
            DISTRITO_EMPRESA = request.DISTRITO_EMPRESA?.Trim(),
            CODIGO_PAIS_EMPRESA = request.CODIGO_PAIS_EMPRESA?.Trim(),
            RAZON_SOCIAL_EMPRESA = request.RAZON_SOCIAL_EMPRESA?.Trim(),
            USUARIO_SOL_EMPRESA = request.USUARIO_SOL_EMPRESA?.Trim(),
            PASS_SOL_EMPRESA = request.PASS_SOL_EMPRESA?.Trim(),
            CONTRA_FIRMA = request.CONTRA_FIRMA?.Trim(),
            TIPO_PROCESO = tipoProceso,
            FECHA_VTO = request.FECHA_VTO?.Trim(),
            FORMA_PAGO = string.IsNullOrWhiteSpace(request.FORMA_PAGO) ? "Contado" : request.FORMA_PAGO.Trim(),
            GLOSA = request.GLOSA?.Trim(),
            RUTA_PFX = rutaPfxNormalizada,
            CODIGO_ANEXO = request.CODIGO_ANEXO?.Trim(),
            CUENTA_DETRACCION = request.CUENTA_DETRACCION?.Trim(),
            MONTO_DETRACCION = request.MONTO_DETRACCION ?? 0m,
            PORCENTAJE_DES = request.PORCENTAJE_DES ?? 0m
        };

        foreach (var detalle in request.detalle ?? Enumerable.Empty<EnviarFacturaDetalleRequest>())
        {
            comprobante.detalle.Add(new CPE_DETALLE
            {
                ITEM = detalle.item,
              UNIDAD_MEDIDA = string.IsNullOrWhiteSpace(detalle.unidadMedida)
                ? "ZZ"
                : detalle.unidadMedida.Trim().ToUpperInvariant(),
                CANTIDAD = detalle.cantidad ?? 0m,
                PRECIO = detalle.precio ?? 0m,
                IMPORTE = detalle.importe ?? 0m,
                IMPUESTO_ICBPER = detalle.impuestoIcbper ?? 0d,
                CANTIDAD_BOLSAS = detalle.cantidadBolsas ?? 0,
                SUNAT_ICBPER = detalle.sunatIcbper ?? 0d,
                PRECIO_TIPO_CODIGO = detalle.precioTipoCodigo?.Trim(),
                IGV = detalle.igv ?? 0m,
                BI_ISC = detalle.biIsc ?? 0m,
                POR_ISC = detalle.porIsc ?? 0m,
                TIPO_ISC = detalle.tipoIsc?.Trim() ?? string.Empty,
                ISC = detalle.isc ?? 0m,
                COD_TIPO_OPERACION = detalle.codTipoOperacion?.Trim(),
                CODIGO = detalle.codigo?.Trim(),
                CODIGO_SUNAT = detalle.codigoSunat?.Trim(),
                DESCRIPCION = detalle.descripcion?.Trim(),
                DESCUENTO = detalle.descuento ?? 0m,
                SUB_TOTAL = detalle.subTotal ?? 0m,
                PRECIO_SIN_IMPUESTO = detalle.precioSinImpuesto ?? 0m
            });
        }

        return comprobante;
    }

    private static CPE MapearNotaCreditoLegacy(EnviarFacturaRequest request, int tipoProceso, string rutaPfxNormalizada)
    {
        var notaCredito = new CPE
        {
            TIPO_OPERACION = request.TIPO_OPERACION?.Trim(),
            HORA_REGISTRO = request.HORA_REGISTRO?.Trim(),
            TOTAL_GRAVADAS = request.TOTAL_GRAVADAS ?? 0m,
            TOTAL_INAFECTA = request.TOTAL_INAFECTA ?? 0m,
            TOTAL_EXONERADAS = request.TOTAL_EXONERADAS ?? 0m,
            TOTAL_GRATUITAS = request.TOTAL_GRATUITAS ?? 0m,
            TOTAL_DESCUENTO = request.TOTAL_DESCUENTO ?? 0m,
            SUB_TOTAL = request.SUB_TOTAL ?? 0m,
            POR_IGV = request.POR_IGV ?? 18m,
            TOTAL_IGV = request.TOTAL_IGV ?? 0m,
            TOTAL_ISC = request.TOTAL_ISC ?? 0m,
            TOTAL_EXPORTACION = request.TOTAL_EXPORTACION ?? 0m,
            TOTAL_OTR_IMP = request.TOTAL_OTR_IMP ?? 0m,
            TOTAL_ICBPER = request.TOTAL_ICBPER ?? 0m,
            TOTAL = request.TOTAL ?? 0m,
            TOTAL_LETRAS = request.TOTAL_LETRAS?.Trim() ?? string.Empty,
            NRO_GUIA_REMISION = request.NRO_GUIA_REMISION?.Trim() ?? string.Empty,
            FECHA_GUIA_REMISION = request.FECHA_GUIA_REMISION?.Trim() ?? string.Empty,
            COD_GUIA_REMISION = request.COD_GUIA_REMISION?.Trim() ?? string.Empty,
            NRO_OTR_COMPROBANTE = request.NRO_OTR_COMPROBANTE?.Trim() ?? string.Empty,
            COD_OTR_COMPROBANTE = request.COD_OTR_COMPROBANTE?.Trim() ?? string.Empty,
            TIPO_COMPROBANTE_MODIFICA = request.TIPO_COMPROBANTE_MODIFICA?.Trim() ?? string.Empty,
            NRO_DOCUMENTO_MODIFICA = request.NRO_DOCUMENTO_MODIFICA?.Trim() ?? string.Empty,
            COD_TIPO_MOTIVO = request.COD_TIPO_MOTIVO?.Trim() ?? string.Empty,
            DESCRIPCION_MOTIVO = request.DESCRIPCION_MOTIVO?.Trim() ?? string.Empty,
            NRO_COMPROBANTE = request.NRO_COMPROBANTE?.Trim(),
            FECHA_DOCUMENTO = request.FECHA_DOCUMENTO?.Trim(),
            COD_TIPO_DOCUMENTO = "07",
            COD_MONEDA = request.COD_MONEDA?.Trim(),
            NRO_DOCUMENTO_CLIENTE = request.NRO_DOCUMENTO_CLIENTE?.Trim(),
            RAZON_SOCIAL_CLIENTE = request.RAZON_SOCIAL_CLIENTE?.Trim(),
            TIPO_DOCUMENTO_CLIENTE = request.TIPO_DOCUMENTO_CLIENTE?.Trim(),
            DIRECCION_CLIENTE = request.DIRECCION_CLIENTE?.Trim(),
            CIUDAD_CLIENTE = request.CIUDAD_CLIENTE?.Trim(),
            COD_PAIS_CLIENTE = request.COD_PAIS_CLIENTE?.Trim(),
            COD_UBIGEO_CLIENTE = request.COD_UBIGEO_CLIENTE?.Trim(),
            DEPARTAMENTO_CLIENTE = request.DEPARTAMENTO_CLIENTE?.Trim(),
            PROVINCIA_CLIENTE = request.PROVINCIA_CLIENTE?.Trim(),
            DISTRITO_CLIENTE = request.DISTRITO_CLIENTE?.Trim(),
            NRO_DOCUMENTO_EMPRESA = request.NRO_DOCUMENTO_EMPRESA?.Trim(),
            TIPO_DOCUMENTO_EMPRESA = request.TIPO_DOCUMENTO_EMPRESA?.Trim(),
            NOMBRE_COMERCIAL_EMPRESA = request.NOMBRE_COMERCIAL_EMPRESA?.Trim(),
            CODIGO_UBIGEO_EMPRESA = request.CODIGO_UBIGEO_EMPRESA?.Trim(),
            DIRECCION_EMPRESA = request.DIRECCION_EMPRESA?.Trim(),
            CONTACTO_EMPRESA = request.CONTACTO_EMPRESA?.Trim(),
            DEPARTAMENTO_EMPRESA = request.DEPARTAMENTO_EMPRESA?.Trim(),
            PROVINCIA_EMPRESA = request.PROVINCIA_EMPRESA?.Trim(),
            DISTRITO_EMPRESA = request.DISTRITO_EMPRESA?.Trim(),
            CODIGO_PAIS_EMPRESA = request.CODIGO_PAIS_EMPRESA?.Trim(),
            RAZON_SOCIAL_EMPRESA = request.RAZON_SOCIAL_EMPRESA?.Trim(),
            USUARIO_SOL_EMPRESA = request.USUARIO_SOL_EMPRESA?.Trim(),
            PASS_SOL_EMPRESA = request.PASS_SOL_EMPRESA?.Trim(),
            CONTRA_FIRMA = request.CONTRA_FIRMA?.Trim(),
            TIPO_PROCESO = tipoProceso,
            FECHA_VTO = request.FECHA_VTO?.Trim(),
            FORMA_PAGO = request.FORMA_PAGO?.Trim(),
            GLOSA = request.GLOSA?.Trim(),
            RUTA_PFX = rutaPfxNormalizada,
            CODIGO_ANEXO = request.CODIGO_ANEXO?.Trim(),
            CUENTA_DETRACCION = request.CUENTA_DETRACCION?.Trim(),
            MONTO_DETRACCION = request.MONTO_DETRACCION ?? 0m,
            PORCENTAJE_DES = request.PORCENTAJE_DES ?? 0m
        };

        foreach (var detalle in request.detalle ?? Enumerable.Empty<EnviarFacturaDetalleRequest>())
        {
            notaCredito.detalle.Add(new CPE_DETALLE
            {
                ITEM = detalle.item,
             UNIDAD_MEDIDA = string.IsNullOrWhiteSpace(detalle.unidadMedida)
    ? "ZZ"
    : detalle.unidadMedida.Trim().ToUpperInvariant(),
                CANTIDAD = detalle.cantidad ?? 0m,
                PRECIO = detalle.precio ?? 0m,
                IMPORTE = detalle.importe ?? 0m,
                IMPUESTO_ICBPER = detalle.impuestoIcbper ?? 0d,
                CANTIDAD_BOLSAS = detalle.cantidadBolsas ?? 0,
                SUNAT_ICBPER = detalle.sunatIcbper ?? 0d,
                PRECIO_TIPO_CODIGO = detalle.precioTipoCodigo?.Trim(),
                IGV = detalle.igv ?? 0m,
                BI_ISC = detalle.biIsc ?? 0m,
                POR_ISC = detalle.porIsc ?? 0m,
                TIPO_ISC = detalle.tipoIsc?.Trim() ?? string.Empty,
                ISC = detalle.isc ?? 0m,
                COD_TIPO_OPERACION = detalle.codTipoOperacion?.Trim(),
                CODIGO = detalle.codigo?.Trim(),
                CODIGO_SUNAT = detalle.codigoSunat?.Trim(),
                DESCRIPCION = detalle.descripcion?.Trim(),
                DESCUENTO = detalle.descuento ?? 0m,
                SUB_TOTAL = detalle.subTotal ?? 0m,
                PRECIO_SIN_IMPUESTO = detalle.precioSinImpuesto ?? 0m
            });
        }

        return notaCredito;
    }

    private async Task<object> RegistrarFacturaEnBaseDatosAsync(
        EnviarFacturaRequest request,
        Dictionary<string, string>? respuestaLegacy,
        CancellationToken cancellationToken,
        bool registrarDocumentoVentaSiNoExiste = false)
    {
        var codSunat = ObtenerValorLegacy(respuestaLegacy, "cod_sunat");
        if (!EsCodigoFacturaAceptado(codSunat))
        {
            return new
            {
                ok = false,
                mensaje = "No se actualizó BD porque SUNAT/OCE no devolvió aceptación de la factura."
            };
        }

        var mensajeSunat = ObtenerValorLegacy(respuestaLegacy, "msj_sunat");
        var hashCpe = ObtenerValorLegacy(respuestaLegacy, "hash_cpe");

        if ((!request.NOTA_ID.HasValue || request.NOTA_ID.Value <= 0) &&
            (!request.DOCU_ID.HasValue || request.DOCU_ID.Value <= 0))
        {
            return registrarDocumentoVentaSiNoExiste
                ? await RegistrarFacturaServicioDirectaEnBaseDatosAsync(request, codSunat, mensajeSunat, hashCpe, cancellationToken)
                : new
                {
                    ok = false,
                    mensaje = "NOTA_ID o DOCU_ID es requerido para actualizar DocumentoVenta en BD."
                };
        }

        return await RegistrarDocumentoVentaEnviadoAsync(
            request.NOTA_ID,
            request.DOCU_ID,
            "01",
            codSunat,
            mensajeSunat,
            hashCpe,
            cancellationToken,
            "factura",
            request.DOCU_PDF_URL ?? request.PdfUrl,
            request.DOCU_XML_URL ?? request.XmlUrl,
            request.DOCU_CDR_URL ?? request.CdrUrl);
    }

    private async Task<object> RegistrarBoletaEnBaseDatosAsync(
        EnviarFacturaRequest request,
        Dictionary<string, string>? respuestaLegacy,
        CancellationToken cancellationToken)
    {
        if ((!request.NOTA_ID.HasValue || request.NOTA_ID.Value <= 0) &&
            (!request.DOCU_ID.HasValue || request.DOCU_ID.Value <= 0))
        {
            return new
            {
                ok = false,
                mensaje = "NOTA_ID o DOCU_ID es requerido para actualizar DocumentoVenta en BD."
            };
        }

        var codSunat = ObtenerValorLegacy(respuestaLegacy, "cod_sunat");
        if (!EsCodigoFacturaAceptado(codSunat))
        {
            return new
            {
                ok = false,
                mensaje = "No se actualizó BD porque SUNAT/OCE no devolvió aceptación de la boleta."
            };
        }

        var mensajeSunat = ObtenerValorLegacy(respuestaLegacy, "msj_sunat");
        var hashCpe = ObtenerValorLegacy(respuestaLegacy, "hash_cpe");

        return await RegistrarDocumentoVentaEnviadoAsync(
            request.NOTA_ID,
            request.DOCU_ID,
            "03",
            codSunat,
            mensajeSunat,
            hashCpe,
            cancellationToken,
            "boleta",
            request.DOCU_PDF_URL ?? request.PdfUrl,
            request.DOCU_XML_URL ?? request.XmlUrl,
            request.DOCU_CDR_URL ?? request.CdrUrl);
    }

    private async Task<object> RegistrarDocumentoVentaEnviadoAsync(
        long? notaIdInput,
        long? docuIdInput,
        string tipoCodigo,
        string? codSunat,
        string? mensajeSunat,
        string? hashCpe,
        CancellationToken cancellationToken,
        string descripcionDocumento,
        string? pdfUrl = null,
        string? xmlUrl = null,
        string? cdrUrl = null)
    {
        var notaId = notaIdInput.GetValueOrDefault();
        var docuId = docuIdInput.GetValueOrDefault();
        var descripcion = string.IsNullOrWhiteSpace(descripcionDocumento) ? "documento" : descripcionDocumento.Trim();

        if (notaId <= 0 && docuId <= 0)
        {
            return new
            {
                ok = false,
                mensaje = $"NOTA_ID o DOCU_ID es requerido para actualizar DocumentoVenta de {descripcion} en BD."
            };
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return new
            {
                ok = false,
                mensaje = "No se encontró la cadena de conexión para actualizar DocumentoVenta."
            };
        }

        const string sqlActualizarDocumento = """
            DECLARE @DocuIdObjetivo numeric(38, 0);

            SELECT TOP (1) @DocuIdObjetivo = d.DocuId
            FROM DocumentoVenta d
            WHERE d.TipoCodigo = @TipoCodigo
              AND d.EstadoSunat IN ('PENDIENTE', 'RECHAZADO')
              AND (
                    (@DocuId > 0 AND d.DocuId = @DocuId)
                    OR (@DocuId <= 0 AND @NotaId > 0 AND d.NotaId = @NotaId)
                  )
            ORDER BY CASE WHEN @DocuId > 0 AND d.DocuId = @DocuId THEN 0 ELSE 1 END,
                     CASE WHEN d.EstadoSunat = 'PENDIENTE' THEN 0 ELSE 1 END,
                     d.DocuId DESC;

            IF @DocuIdObjetivo IS NOT NULL
            BEGIN
                UPDATE d
                SET d.EstadoSunat = 'ENVIADO',
                d.CodigoSunat = @CodigoSunat,
                d.MensajeSunat = @MensajeSunat,
                d.DocuHash = CASE WHEN NULLIF(@DocuHash, '') IS NULL THEN d.DocuHash ELSE @DocuHash END,
                d.DocuEstado = CASE WHEN d.DocuEstado = 'RECHAZADO' THEN 'EMITIDO' ELSE d.DocuEstado END
                FROM DocumentoVenta d
                WHERE d.DocuId = @DocuIdObjetivo;

                UPDATE DocumentoVentaCpeWeb
                SET DocuPdfUrl = CASE WHEN NULLIF(@DocuPdfUrl, '') IS NULL THEN DocuPdfUrl ELSE @DocuPdfUrl END,
                    DocuXmlUrl = CASE WHEN NULLIF(@DocuXmlUrl, '') IS NULL THEN DocuXmlUrl ELSE @DocuXmlUrl END,
                    DocuCdrUrl = CASE WHEN NULLIF(@DocuCdrUrl, '') IS NULL THEN DocuCdrUrl ELSE @DocuCdrUrl END
                WHERE DocuId = @DocuIdObjetivo;

                IF @@ROWCOUNT = 0
                BEGIN
                    INSERT INTO DocumentoVentaCpeWeb (DocuId, DocuPdfUrl, DocuXmlUrl, DocuCdrUrl)
                    VALUES (@DocuIdObjetivo, @DocuPdfUrl, @DocuXmlUrl, @DocuCdrUrl);
                END
            END

            SELECT CASE WHEN @DocuIdObjetivo IS NULL THEN 0 ELSE 1 END;
            """;

        const string sqlActualizarDetalle = """
            UPDATE DetallePedido
            SET DetalleEstado = 'EMITIDO'
            WHERE NotaId = @NotaId
              AND DetalleEstado = 'PENDIENTE';
            """;

        try
        {
            await using var con = new SqlConnection(connectionString);
            await con.OpenAsync(cancellationToken);
            await using var tx = await con.BeginTransactionAsync(cancellationToken);

            await using var cmd = new SqlCommand(sqlActualizarDocumento, con, (SqlTransaction)tx);
            cmd.Parameters.AddWithValue("@NotaId", notaId);
            cmd.Parameters.AddWithValue("@DocuId", docuId);
            cmd.Parameters.AddWithValue("@TipoCodigo", (tipoCodigo ?? string.Empty).Trim());
            cmd.Parameters.AddWithValue("@CodigoSunat", (object?)codSunat ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@MensajeSunat", (object?)mensajeSunat ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@DocuHash", (object?)hashCpe ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@DocuPdfUrl", NormalizarUrlDocumento(pdfUrl));
            cmd.Parameters.AddWithValue("@DocuXmlUrl", NormalizarUrlDocumento(xmlUrl));
            cmd.Parameters.AddWithValue("@DocuCdrUrl", NormalizarUrlDocumento(cdrUrl));

            var filasAfectadas = Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken) ?? 0, CultureInfo.InvariantCulture);
            if (filasAfectadas <= 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return new
                {
                    ok = false,
                    mensaje = docuId > 0
                        ? $"No se encontró DocumentoVenta en estado PENDIENTE/RECHAZADO para DocuId={docuId}, TipoCodigo={tipoCodigo} ({descripcion})."
                        : $"No se encontró DocumentoVenta en estado PENDIENTE/RECHAZADO para NotaId={notaId}, TipoCodigo={tipoCodigo} ({descripcion})."
                };
            }

            if (notaId > 0 && (tipoCodigo == "01" || tipoCodigo == "03"))
            {
                await using var cmdDetalle = new SqlCommand(sqlActualizarDetalle, con, (SqlTransaction)tx);
                cmdDetalle.Parameters.AddWithValue("@NotaId", notaId);
                await cmdDetalle.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);

            return new
            {
                ok = true,
                accion_bd = "actualizar_documentoventa_enviado",
                estado_sunat = "ENVIADO",
                cod_sunat = codSunat,
                msj_sunat = mensajeSunat,
                mensaje = $"SUNAT/OCE aceptó la {descripcion} y se actualizó DocumentoVenta a ENVIADO."
            };
        }
        catch (Exception ex)
        {
            return new
            {
                ok = false,
                mensaje = $"SUNAT/OCE aceptó la {descripcion}, pero falló la actualización en BD: {ex.Message}"
            };
        }
    }

    private async Task<(bool Ok, long DocuId, string NroComprobante, string Mensaje)> PrepararNotaCreditoServicioEnBdAsync(
        EnviarFacturaRequest request,
        CancellationToken cancellationToken)
    {
        var origen = await ObtenerOrigenNotaCreditoDesdeBdAsync(request, cancellationToken);
        if (origen is null)
        {
            return (false, 0, request.NRO_COMPROBANTE ?? string.Empty, "No se encontró la factura origen para registrar la nota de crédito.");
        }

        if (!string.Equals(origen.TipoCodigo, "01", StringComparison.Ordinal))
        {
            return (false, 0, request.NRO_COMPROBANTE ?? string.Empty, "El documento origen no es una FACTURA.");
        }

        var (serieNc, numeroNc) = SepararSerieNumeroComprobante(request.NRO_COMPROBANTE);
        if (string.IsNullOrWhiteSpace(serieNc) || string.IsNullOrWhiteSpace(numeroNc))
        {
            return (false, 0, request.NRO_COMPROBANTE ?? string.Empty, "NRO_COMPROBANTE debe tener formato SERIE-NUMERO.");
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return (false, 0, request.NRO_COMPROBANTE ?? string.Empty, "No se encontró la cadena de conexión.");
        }

        var fechaEmision = DateTime.TryParseExact(
            request.FECHA_DOCUMENTO?.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var fechaTmp)
            ? fechaTmp.Date
            : ObtenerAhoraCpe().Date;
        var fechaPago = ObtenerFechaVencimientoDocumento(request, fechaEmision);
        var concepto = string.IsNullOrWhiteSpace(request.DESCRIPCION_MOTIVO)
            ? DocuConceptoNotaCreditoDefault
            : request.DESCRIPCION_MOTIVO!.Trim();
        if (concepto.Length > 80)
        {
            concepto = concepto[..80];
        }

        const string sqlBuscar = """
            SELECT TOP (1) DocuId, EstadoSunat
            FROM DocumentoVenta WITH (UPDLOCK, HOLDLOCK)
            WHERE TipoCodigo = '07'
              AND LTRIM(RTRIM(ISNULL(DocuSerie, ''))) = @DocuSerie
              AND LTRIM(RTRIM(ISNULL(DocuNumero, ''))) = @DocuNumero
              AND (@CompaniaId <= 0 OR CompaniaId = @CompaniaId)
            ORDER BY DocuId DESC;
            """;

        const string sqlInsertar = """
            DECLARE @Nuevo TABLE (DocuId numeric(38, 0));

            INSERT INTO DocumentoVenta
            (
                CompaniaId, NotaId, DocuDocumento, DocuNumero, ClienteId, DocuRegistro,
                DocuEmision, DocuCondicion, DocuLetras, DocuSubTotal, DocuIgv, DocuTotal,
                DocuSaldo, DocuUsuario, DocuEstado, DocuSerie, TipoCodigo, DocuAdicional,
                DocuAsociado, DocuConcepto, DocuOperacion, DocuTransaccion, DocuNroGuia, DocuHash, EstadoSunat, ICBPER,
                CodigoSunat, MensajeSunat, DocuGravada, DocuDescuento, EnvioCorreo,
                FormaPago, EntidadBancaria, NroOperacion, Efectivo, Deposito
            )
            OUTPUT INSERTED.DocuId INTO @Nuevo
            VALUES
            (
                @CompaniaId, @NotaId, 'NOTA DE CREDITO', @DocuNumero, @ClienteId, GETDATE(),
                @DocuEmision, 'ALCONTADO', @TotalLetras, @SubTotal, @Igv, @Total,
                0, @Usuario, 'EMITIDO', @DocuSerie, '07', 0,
                @DocuAsociado, @Concepto, @DocuOperacion, @DocuTransaccion, @NroReferencia, '', 'PENDIENTE', @Icbper,
                '', '', @Gravada, @Descuento, '',
                @FormaPago, @EntidadBancaria, @NroOperacion, @Efectivo, @Deposito
            );

            SELECT TOP (1) DocuId FROM @Nuevo;
            """;

        const string sqlActualizar = """
            UPDATE DocumentoVenta
            SET NotaId = @NotaId,
                ClienteId = @ClienteId,
                DocuEmision = @DocuEmision,
                DocuCondicion = 'ALCONTADO',
                DocuLetras = @TotalLetras,
                DocuSubTotal = @SubTotal,
                DocuIgv = @Igv,
                DocuTotal = @Total,
                DocuSaldo = 0,
                DocuUsuario = @Usuario,
                DocuEstado = 'EMITIDO',
                DocuAdicional = 0,
                DocuAsociado = @DocuAsociado,
                DocuConcepto = @Concepto,
                DocuOperacion = @DocuOperacion,
                DocuTransaccion = @DocuTransaccion,
                DocuNroGuia = @NroReferencia,
                EstadoSunat = 'PENDIENTE',
                ICBPER = @Icbper,
                CodigoSunat = '',
                MensajeSunat = '',
                DocuGravada = @Gravada,
                DocuDescuento = @Descuento,
                FormaPago = @FormaPago,
                EntidadBancaria = @EntidadBancaria,
                NroOperacion = @NroOperacion,
                Efectivo = @Efectivo,
                Deposito = @Deposito
            WHERE DocuId = @DocuId;
            """;

        const string sqlEliminarDetalle = "DELETE FROM DetalleDocumento WHERE DocuId = @DocuId;";

        const string sqlInsertarDetalle = """
            DECLARE @IdProducto numeric(20, 0) = NULL;

            SELECT TOP (1) @IdProducto = IdProducto
            FROM Producto
            WHERE NULLIF(LTRIM(RTRIM(ISNULL(ProductoCodigo, ''))), '') = NULLIF(@CodigoProducto, '');

            INSERT INTO DetalleDocumento
            (
                DocuId, IdProducto, DetalleCantidad, DetallPrecio, DetalleImporte,
                DetalleNotaId, DetalleUM, ValorUM, DetalleDescripcion
            )
            VALUES
            (
                @DocuId, @IdProducto, @Cantidad, @Precio, @Importe,
                NULL, @UnidadMedida, 1, @Descripcion
            );
            """;

        try
        {
            await using var con = new SqlConnection(connectionString);
            await con.OpenAsync(cancellationToken);
            await using var tx = await con.BeginTransactionAsync(cancellationToken);

            long docuId = 0;
            string estadoSunatExistente = string.Empty;

            await using (var cmdBuscar = new SqlCommand(sqlBuscar, con, (SqlTransaction)tx))
            {
                cmdBuscar.Parameters.AddWithValue("@DocuSerie", serieNc.Trim());
                cmdBuscar.Parameters.AddWithValue("@DocuNumero", numeroNc.Trim());
                cmdBuscar.Parameters.AddWithValue("@CompaniaId", origen.CompaniaId);

                await using var reader = await cmdBuscar.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                {
                    docuId = reader["DocuId"] == DBNull.Value ? 0L : Convert.ToInt64(reader["DocuId"], CultureInfo.InvariantCulture);
                    estadoSunatExistente = reader["EstadoSunat"]?.ToString()?.Trim() ?? string.Empty;
                }
            }

            if (docuId > 0 && string.Equals(estadoSunatExistente, "ENVIADO", StringComparison.OrdinalIgnoreCase))
            {
                await tx.RollbackAsync(cancellationToken);
                return (false, docuId, $"{serieNc}-{numeroNc}", "La nota de crédito ya está ENVIADA en BD. Genere un nuevo correlativo.");
            }

            async Task AgregarParametrosCabecera(SqlCommand cmd)
            {
                cmd.Parameters.AddWithValue("@CompaniaId", origen.CompaniaId);
                cmd.Parameters.AddWithValue("@NotaId", origen.NotaId > 0 ? origen.NotaId : DBNull.Value);
                cmd.Parameters.AddWithValue("@ClienteId", origen.ClienteId);
                cmd.Parameters.AddWithValue("@DocuEmision", fechaEmision);
                cmd.Parameters.AddWithValue("@TotalLetras", (object?)request.TOTAL_LETRAS?.Trim() ?? DBNull.Value);
                cmd.Parameters.AddWithValue("@SubTotal", request.SUB_TOTAL ?? origen.SubTotal);
                cmd.Parameters.AddWithValue("@Igv", request.TOTAL_IGV ?? origen.Igv);
                cmd.Parameters.AddWithValue("@Total", request.TOTAL ?? origen.Total);
                cmd.Parameters.AddWithValue("@Usuario", string.IsNullOrWhiteSpace(request.USUARIO) ? origen.Usuario : request.USUARIO!.Trim());
                cmd.Parameters.AddWithValue("@DocuSerie", serieNc.Trim());
                cmd.Parameters.AddWithValue("@DocuNumero", numeroNc.Trim());
                cmd.Parameters.AddWithValue("@DocuAsociado", origen.DocuId.ToString(CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("@Concepto", concepto);
                cmd.Parameters.AddWithValue("@DocuOperacion", origen.Operacion);
                cmd.Parameters.AddWithValue("@DocuTransaccion", origen.Transaccion);
                cmd.Parameters.AddWithValue("@NroReferencia", (request.NRO_DOCUMENTO_MODIFICA ?? $"{origen.Serie}-{origen.Numero}").Trim());
                cmd.Parameters.AddWithValue("@Icbper", request.TOTAL_ICBPER ?? origen.Icbper);
                cmd.Parameters.AddWithValue("@Gravada", request.TOTAL_GRAVADAS ?? request.SUB_TOTAL ?? origen.Gravada);
                cmd.Parameters.AddWithValue("@Descuento", request.TOTAL_DESCUENTO ?? origen.Descuento);
                cmd.Parameters.AddWithValue("@FormaPago", string.IsNullOrWhiteSpace(request.FORMA_PAGO) ? origen.FormaPago : request.FORMA_PAGO!.Trim());
                cmd.Parameters.AddWithValue("@EntidadBancaria", origen.EntidadBancaria);
                cmd.Parameters.AddWithValue("@NroOperacion", origen.NroOperacion);
                cmd.Parameters.AddWithValue("@Efectivo", origen.Efectivo > 0m ? -origen.Efectivo : origen.Efectivo);
                cmd.Parameters.AddWithValue("@Deposito", origen.Deposito > 0m ? -origen.Deposito : origen.Deposito);
                cmd.Parameters.AddWithValue("@ClienteRazon", string.IsNullOrWhiteSpace(request.RAZON_SOCIAL_CLIENTE) ? origen.ClienteRazon : request.RAZON_SOCIAL_CLIENTE!.Trim());
                cmd.Parameters.AddWithValue("@ClienteRuc", string.Equals((request.TIPO_DOCUMENTO_CLIENTE ?? string.Empty).Trim(), "6", StringComparison.Ordinal)
                    ? (object)(request.NRO_DOCUMENTO_CLIENTE ?? string.Empty).Trim()
                    : (object)origen.ClienteRuc);
                cmd.Parameters.AddWithValue("@ClienteDni", !string.Equals((request.TIPO_DOCUMENTO_CLIENTE ?? string.Empty).Trim(), "6", StringComparison.Ordinal)
                    ? (object)(request.NRO_DOCUMENTO_CLIENTE ?? string.Empty).Trim()
                    : (object)origen.ClienteDni);
                cmd.Parameters.AddWithValue("@DireccionFiscal", string.IsNullOrWhiteSpace(request.DIRECCION_CLIENTE) ? origen.DireccionFiscal : request.DIRECCION_CLIENTE!.Trim());

                await Task.CompletedTask;
            }

            if (docuId <= 0)
            {
                await using var cmdInsertar = new SqlCommand(sqlInsertar, con, (SqlTransaction)tx);
                await AgregarParametrosCabecera(cmdInsertar);
                var value = await cmdInsertar.ExecuteScalarAsync(cancellationToken);
                docuId = value == null || value == DBNull.Value ? 0L : Convert.ToInt64(value, CultureInfo.InvariantCulture);
            }
            else
            {
                await using var cmdActualizar = new SqlCommand(sqlActualizar, con, (SqlTransaction)tx);
                cmdActualizar.Parameters.AddWithValue("@DocuId", docuId);
                await AgregarParametrosCabecera(cmdActualizar);
                await cmdActualizar.ExecuteNonQueryAsync(cancellationToken);
            }

            if (docuId <= 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return (false, 0, $"{serieNc}-{numeroNc}", "No se pudo registrar DocumentoVenta de nota de crédito.");
            }

            await GuardarDocumentoVentaCpeWebAsync(
                con,
                (SqlTransaction)tx,
                docuId,
                string.IsNullOrWhiteSpace(request.RAZON_SOCIAL_CLIENTE) ? origen.ClienteRazon : request.RAZON_SOCIAL_CLIENTE!.Trim(),
                string.Equals((request.TIPO_DOCUMENTO_CLIENTE ?? string.Empty).Trim(), "6", StringComparison.Ordinal)
                    ? (request.NRO_DOCUMENTO_CLIENTE ?? string.Empty).Trim()
                    : origen.ClienteRuc,
                !string.Equals((request.TIPO_DOCUMENTO_CLIENTE ?? string.Empty).Trim(), "6", StringComparison.Ordinal)
                    ? (request.NRO_DOCUMENTO_CLIENTE ?? string.Empty).Trim()
                    : origen.ClienteDni,
                string.IsNullOrWhiteSpace(request.DIRECCION_CLIENTE) ? origen.DireccionFiscal : request.DIRECCION_CLIENTE!.Trim(),
                cancellationToken: cancellationToken);

            await ActualizarDocuFechaPagoSiExisteAsync(con, (SqlTransaction)tx, docuId, fechaPago, cancellationToken);

            await using (var cmdEliminarDetalle = new SqlCommand(sqlEliminarDetalle, con, (SqlTransaction)tx))
            {
                cmdEliminarDetalle.Parameters.AddWithValue("@DocuId", docuId);
                await cmdEliminarDetalle.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var item in request.detalle.Where(x => x is not null))
            {
                await using var cmdDetalle = new SqlCommand(sqlInsertarDetalle, con, (SqlTransaction)tx);
                cmdDetalle.Parameters.AddWithValue("@DocuId", docuId);
                cmdDetalle.Parameters.AddWithValue("@CodigoProducto", (object?)item.codigo?.Trim() ?? DBNull.Value);
                cmdDetalle.Parameters.AddWithValue("@Cantidad", item.cantidad ?? 0m);
                cmdDetalle.Parameters.AddWithValue("@Precio", item.precio ?? 0m);
                cmdDetalle.Parameters.AddWithValue("@Importe", item.importe ?? 0m);
                cmdDetalle.Parameters.AddWithValue("@UnidadMedida", (object?)item.unidadMedida?.Trim() ?? DBNull.Value);
                cmdDetalle.Parameters.AddWithValue("@Descripcion", (object?)item.descripcion?.Trim() ?? DBNull.Value);
                await cmdDetalle.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            return (true, docuId, $"{serieNc}-{numeroNc}", docuId > 0 && string.IsNullOrWhiteSpace(estadoSunatExistente)
                ? "Nota de crédito registrada en BD como PENDIENTE."
                : "Nota de crédito preparada en BD como PENDIENTE.");
        }
        catch (Exception ex)
        {
            return (false, 0, request.NRO_COMPROBANTE ?? string.Empty, $"No se pudo preparar la nota de crédito en BD: {ex.Message}");
        }
    }

    private async Task<bool> EsDocumentoVentaTipoAsync(long docuId, string tipoCodigo, CancellationToken cancellationToken)
    {
        if (docuId <= 0 || string.IsNullOrWhiteSpace(tipoCodigo))
        {
            return false;
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return false;
        }

        const string sql = """
            SELECT TOP (1) 1
            FROM DocumentoVenta
            WHERE DocuId = @DocuId
              AND TipoCodigo = @TipoCodigo;
            """;

        await using var con = new SqlConnection(connectionString);
        await using var cmd = new SqlCommand(sql, con);
        cmd.Parameters.AddWithValue("@DocuId", docuId);
        cmd.Parameters.AddWithValue("@TipoCodigo", tipoCodigo.Trim());
        await con.OpenAsync(cancellationToken);
        var value = await cmd.ExecuteScalarAsync(cancellationToken);
        return value != null && value != DBNull.Value;
    }

    private async Task<object> RegistrarFacturaServicioDirectaEnBaseDatosAsync(
        EnviarFacturaRequest request,
        string? codSunat,
        string? mensajeSunat,
        string? hashCpe,
        CancellationToken cancellationToken)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return new
            {
                ok = false,
                mensaje = "No se encontró la cadena de conexión para registrar la factura de servicio en BD."
            };
        }

        var (serie, numero) = SepararSerieNumeroComprobante(request.NRO_COMPROBANTE);
        if (string.IsNullOrWhiteSpace(serie) || string.IsNullOrWhiteSpace(numero))
        {
            return new
            {
                ok = false,
                mensaje = "No se pudo registrar en BD: NRO_COMPROBANTE debe tener formato SERIE-NUMERO."
            };
        }

        var fechaEmision = DateTime.TryParseExact(
            request.FECHA_DOCUMENTO?.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var fechaTmp)
            ? fechaTmp.Date
            : DateTime.Today;
        var fechaPago = ObtenerFechaVencimientoDocumento(request, fechaEmision);
        var total = request.TOTAL ?? 0m;
        var montoDetraccion = request.MONTO_DETRACCION ?? 0m;
        var saldo = total - montoDetraccion;
        if (saldo < 0m)
        {
            saldo = 0m;
        }

        var concepto = !string.IsNullOrWhiteSpace(request.GLOSA)
            ? request.GLOSA!.Trim()
            : request.detalle.FirstOrDefault(x => x is not null && !string.IsNullOrWhiteSpace(x.descripcion))?.descripcion?.Trim() ?? "FACTURA DE SERVICIO";
        if (concepto.Length > 80)
        {
            concepto = concepto[..80];
        }

        const string sqlCabecera = """
            DECLARE @CompaniaIdResolved int = NULLIF(@CompaniaIdInput, 0);

            IF @CompaniaIdResolved IS NULL
            BEGIN
                SELECT TOP (1) @CompaniaIdResolved = CompaniaId
                FROM Compania
                WHERE LTRIM(RTRIM(ISNULL(CompaniaRUC, ''))) = @RucEmpresa;
            END;

            DECLARE @ClienteIdResolved numeric(20, 0) = NULLIF(@ClienteIdInput, 0);

            IF @ClienteIdResolved IS NULL
            BEGIN
                SELECT TOP (1) @ClienteIdResolved = ClienteId
                FROM Cliente
                WHERE (@TipoDocumentoCliente = '6' AND LTRIM(RTRIM(ISNULL(ClienteRuc, ''))) = @NroDocumentoCliente)
                   OR (@TipoDocumentoCliente <> '6' AND LTRIM(RTRIM(ISNULL(ClienteDni, ''))) = @NroDocumentoCliente);
            END;

            DECLARE @DocuIdExistente numeric(38, 0);

            SELECT TOP (1) @DocuIdExistente = d.DocuId
            FROM DocumentoVenta d
            WHERE d.TipoCodigo = '01'
              AND LTRIM(RTRIM(ISNULL(d.DocuSerie, ''))) = @DocuSerie
              AND LTRIM(RTRIM(ISNULL(d.DocuNumero, ''))) = @DocuNumero
              AND (@CompaniaIdResolved IS NULL OR d.CompaniaId = @CompaniaIdResolved)
            ORDER BY d.DocuId DESC;

            IF @DocuIdExistente IS NOT NULL
            BEGIN
                UPDATE DocumentoVenta
                SET EstadoSunat = 'ENVIADO',
                    CodigoSunat = @CodigoSunat,
                    MensajeSunat = @MensajeSunat,
                    DocuHash = CASE WHEN NULLIF(@DocuHash, '') IS NULL THEN DocuHash ELSE @DocuHash END,
                    DocuCondicion = @DocuCondicionServicio,
                    DocuAsociado = CASE
                        WHEN UPPER(LTRIM(RTRIM(ISNULL(DocuAsociado, '')))) = @DocuAsociadoServicio THEN ''
                        ELSE DocuAsociado
                    END,
                    DocuEstado = CASE WHEN DocuEstado = 'RECHAZADO' THEN 'EMITIDO' ELSE DocuEstado END
                WHERE DocuId = @DocuIdExistente;

                SELECT @DocuIdExistente AS DocuId, CAST(0 AS bit) AS Insertado;
                RETURN;
            END;

            DECLARE @Nuevo TABLE (DocuId numeric(38, 0));

            INSERT INTO DocumentoVenta
            (
                CompaniaId, NotaId, DocuDocumento, DocuNumero, ClienteId, DocuRegistro,
                DocuEmision, DocuCondicion, DocuLetras, DocuSubTotal, DocuIgv, DocuTotal,
                DocuSaldo, DocuUsuario, DocuEstado, DocuSerie, TipoCodigo, DocuAdicional,
                DocuAsociado, DocuConcepto, DocuNroGuia, DocuHash, EstadoSunat, ICBPER,
                CodigoSunat, MensajeSunat, DocuGravada, DocuDescuento, EnvioCorreo,
                FormaPago, EntidadBancaria, NroOperacion, Efectivo, Deposito
            )
            OUTPUT INSERTED.DocuId INTO @Nuevo
            VALUES
            (
                @CompaniaIdResolved, NULL, 'FACTURA', @DocuNumero, @ClienteIdResolved, GETDATE(),
                @DocuEmision, @DocuCondicionServicio, @TotalLetras, @SubTotal, @Igv, @Total,
                @Saldo, @Usuario, 'EMITIDO', @DocuSerie, '01', 0,
                '', @Concepto, '', @DocuHash, 'ENVIADO', @Icbper,
                @CodigoSunat, @MensajeSunat, @Gravada, @Descuento, '',
                @FormaPago, '', '', 0, 0
            );

            SELECT TOP (1) DocuId, CAST(1 AS bit) AS Insertado FROM @Nuevo;
            """;

        const string sqlDetalle = """
            DECLARE @IdProducto numeric(20, 0);

            SELECT TOP (1) @IdProducto = IdProducto
            FROM Producto
            WHERE LTRIM(RTRIM(ISNULL(ProductoCodigo, ''))) = @CodigoProducto;

            INSERT INTO DetalleDocumento
            (
                DocuId, IdProducto, DetalleCantidad, DetallPrecio, DetalleImporte,
                DetalleNotaId, DetalleUM, ValorUM, DetalleDescripcion
            )
            VALUES
            (
                @DocuId, @IdProducto, @Cantidad, @Precio, @Importe,
                NULL, @UnidadMedida, 1, @Descripcion
            );
            """;

        try
        {
            await using var con = new SqlConnection(connectionString);
            await con.OpenAsync(cancellationToken);
            await using var tx = await con.BeginTransactionAsync(cancellationToken);

            await using var cmd = new SqlCommand(sqlCabecera, con, (SqlTransaction)tx);
            cmd.Parameters.AddWithValue("@CompaniaIdInput", request.COMPANIA_ID ?? 0);
            cmd.Parameters.AddWithValue("@RucEmpresa", (request.NRO_DOCUMENTO_EMPRESA ?? string.Empty).Trim());
            cmd.Parameters.AddWithValue("@ClienteIdInput", request.CLIENTE_ID ?? 0L);
            cmd.Parameters.AddWithValue("@TipoDocumentoCliente", (request.TIPO_DOCUMENTO_CLIENTE ?? string.Empty).Trim());
            cmd.Parameters.AddWithValue("@NroDocumentoCliente", (request.NRO_DOCUMENTO_CLIENTE ?? string.Empty).Trim());
            cmd.Parameters.AddWithValue("@DocuSerie", serie.Trim());
            cmd.Parameters.AddWithValue("@DocuNumero", numero.Trim());
            cmd.Parameters.AddWithValue("@CodigoSunat", (object?)codSunat ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@MensajeSunat", (object?)mensajeSunat ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@DocuHash", (object?)hashCpe ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@DocuPdfUrl", NormalizarUrlDocumento(request.DOCU_PDF_URL ?? request.PdfUrl));
            cmd.Parameters.AddWithValue("@DocuXmlUrl", NormalizarUrlDocumento(request.DOCU_XML_URL ?? request.XmlUrl));
            cmd.Parameters.AddWithValue("@DocuCdrUrl", NormalizarUrlDocumento(request.DOCU_CDR_URL ?? request.CdrUrl));
            cmd.Parameters.AddWithValue("@DocuEmision", fechaEmision);
            cmd.Parameters.AddWithValue("@FormaPago", string.IsNullOrWhiteSpace(request.FORMA_PAGO) ? "Contado" : request.FORMA_PAGO.Trim());
            cmd.Parameters.AddWithValue("@TotalLetras", (object?)request.TOTAL_LETRAS?.Trim() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SubTotal", request.SUB_TOTAL ?? 0m);
            cmd.Parameters.AddWithValue("@Igv", request.TOTAL_IGV ?? 0m);
            cmd.Parameters.AddWithValue("@Total", total);
            cmd.Parameters.AddWithValue("@Saldo", saldo);
            cmd.Parameters.AddWithValue("@Usuario", (object?)request.USUARIO?.Trim() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Concepto", concepto);
            cmd.Parameters.AddWithValue("@Icbper", request.TOTAL_ICBPER ?? 0m);
            cmd.Parameters.AddWithValue("@Gravada", request.TOTAL_GRAVADAS ?? request.SUB_TOTAL ?? 0m);
            cmd.Parameters.AddWithValue("@Descuento", request.TOTAL_DESCUENTO ?? 0m);
            cmd.Parameters.AddWithValue("@ClienteRazon", (object?)request.RAZON_SOCIAL_CLIENTE?.Trim() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@ClienteRuc", string.Equals((request.TIPO_DOCUMENTO_CLIENTE ?? string.Empty).Trim(), "6", StringComparison.Ordinal)
                ? (object)(request.NRO_DOCUMENTO_CLIENTE ?? string.Empty).Trim()
                : DBNull.Value);
            cmd.Parameters.AddWithValue("@ClienteDni", !string.Equals((request.TIPO_DOCUMENTO_CLIENTE ?? string.Empty).Trim(), "6", StringComparison.Ordinal)
                ? (object)(request.NRO_DOCUMENTO_CLIENTE ?? string.Empty).Trim()
                : DBNull.Value);
            cmd.Parameters.AddWithValue("@DireccionFiscal", (object?)request.DIRECCION_CLIENTE?.Trim() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@DocuAsociadoServicio", DocuAsociadoFacturaServicioOse);
            cmd.Parameters.AddWithValue("@DocuCondicionServicio", DocuCondicionFacturaServicio);

            long docuId;
            bool insertado;
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                if (!await reader.ReadAsync(cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new
                    {
                        ok = false,
                        mensaje = "SUNAT/OCE aceptó la factura, pero no se pudo obtener el DocuId registrado en BD."
                    };
                }

                docuId = Convert.ToInt64(reader["DocuId"], CultureInfo.InvariantCulture);
                insertado = reader["Insertado"] != DBNull.Value && Convert.ToBoolean(reader["Insertado"], CultureInfo.InvariantCulture);
            }

            await GuardarDocumentoVentaCpeWebAsync(
                con,
                (SqlTransaction)tx,
                docuId,
                request.RAZON_SOCIAL_CLIENTE?.Trim(),
                string.Equals((request.TIPO_DOCUMENTO_CLIENTE ?? string.Empty).Trim(), "6", StringComparison.Ordinal)
                    ? (request.NRO_DOCUMENTO_CLIENTE ?? string.Empty).Trim()
                    : null,
                !string.Equals((request.TIPO_DOCUMENTO_CLIENTE ?? string.Empty).Trim(), "6", StringComparison.Ordinal)
                    ? (request.NRO_DOCUMENTO_CLIENTE ?? string.Empty).Trim()
                    : null,
                request.DIRECCION_CLIENTE?.Trim(),
                NormalizarUrlDocumentoTexto(request.DOCU_PDF_URL ?? request.PdfUrl),
                NormalizarUrlDocumentoTexto(request.DOCU_XML_URL ?? request.XmlUrl),
                NormalizarUrlDocumentoTexto(request.DOCU_CDR_URL ?? request.CdrUrl),
                cancellationToken: cancellationToken);

            await ActualizarDocuFechaPagoSiExisteAsync(con, (SqlTransaction)tx, docuId, fechaPago, cancellationToken);

            if (insertado)
            {
                foreach (var item in request.detalle.Where(x => x is not null))
                {
                    await using var cmdDetalle = new SqlCommand(sqlDetalle, con, (SqlTransaction)tx);
                    cmdDetalle.Parameters.AddWithValue("@DocuId", docuId);
                    cmdDetalle.Parameters.AddWithValue("@CodigoProducto", (object?)item.codigo?.Trim() ?? DBNull.Value);
                    cmdDetalle.Parameters.AddWithValue("@Cantidad", item.cantidad ?? 0m);
                    cmdDetalle.Parameters.AddWithValue("@Precio", item.precio ?? 0m);
                    cmdDetalle.Parameters.AddWithValue("@Importe", item.importe ?? 0m);
                    cmdDetalle.Parameters.AddWithValue("@UnidadMedida", (object?)item.unidadMedida?.Trim() ?? DBNull.Value);
                    cmdDetalle.Parameters.AddWithValue("@Descripcion", (object?)item.descripcion?.Trim() ?? DBNull.Value);
                    await cmdDetalle.ExecuteNonQueryAsync(cancellationToken);
                }
            }

            await tx.CommitAsync(cancellationToken);

            return new
            {
                ok = true,
                accion_bd = insertado ? "insertar_documentoventa_servicio" : "actualizar_documentoventa_existente",
                docu_id = docuId,
                fecha_vencimiento = fechaPago?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
                fechaPago = fechaPago?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
                pdf_url = request.DOCU_PDF_URL ?? request.PdfUrl ?? string.Empty,
                xml_url = request.DOCU_XML_URL ?? request.XmlUrl ?? string.Empty,
                cdr_url = request.DOCU_CDR_URL ?? request.CdrUrl ?? string.Empty,
                archivos_cpe_error = request.ErrorArchivosCpe ?? string.Empty,
                estado_sunat = "ENVIADO",
                cod_sunat = codSunat,
                msj_sunat = mensajeSunat,
                mensaje = insertado
                    ? "SUNAT/OCE aceptó la factura de servicio y se registró DocumentoVenta en BD."
                    : "SUNAT/OCE aceptó la factura de servicio y se actualizó DocumentoVenta existente en BD."
            };
        }
        catch (Exception ex)
        {
            return new
            {
                ok = false,
                mensaje = $"SUNAT/OCE aceptó la factura de servicio, pero falló el registro directo en BD: {ex.Message}"
            };
        }
    }

    private static EstadoResultadoSunat ResolverEstadoResultadoSunat(string? flgRta, string? codSunat, bool rechazarCodigoSunatNoAceptado = false)
    {
        if (!int.TryParse((codSunat ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var codigo))
        {
            // Si no hay codigo SUNAT parseable y flg_rta != 1, tratamos como pendiente de reintento.
            return EstadoResultadoSunat.MantenerPendiente;
        }

        // Rechazos SUNAT definitivos: deben registrarse como RECHAZADO
        // incluso si el gateway devolvio flg_rta=0.
        if (codigo == 1033 || (codigo >= 2000 && codigo <= 3999))
        {
            return EstadoResultadoSunat.Rechazado;
        }

        if (rechazarCodigoSunatNoAceptado && codigo != 0)
        {
            return EstadoResultadoSunat.Rechazado;
        }

        if (!string.Equals((flgRta ?? string.Empty).Trim(), "1", StringComparison.Ordinal))
        {
            return EstadoResultadoSunat.MantenerPendiente;
        }

        return EstadoResultadoSunat.MantenerPendiente;
    }

    private async Task<object> RegistrarResultadoNoAceptadoDocumentoVentaAsync(
        EnviarFacturaRequest request,
        string tipoCodigo,
        Dictionary<string, string>? respuestaLegacy,
        CancellationToken cancellationToken,
        string descripcionDocumento = "documento",
        bool rechazarCodigoSunatNoAceptado = false)
    {
        var notaId = request.NOTA_ID.GetValueOrDefault();
        var docuId = request.DOCU_ID.GetValueOrDefault();
        var descripcion = string.IsNullOrWhiteSpace(descripcionDocumento) ? "documento" : descripcionDocumento.Trim();

        if (notaId <= 0 && docuId <= 0)
        {
            return new
            {
                ok = false,
                mensaje = $"NOTA_ID o DOCU_ID es requerido para registrar estado no aceptado de {descripcion} en BD."
            };
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return new
            {
                ok = false,
                mensaje = "No se encontró la cadena de conexión para registrar estado no aceptado."
            };
        }

        var flgRta = ObtenerValorLegacy(respuestaLegacy, "flg_rta", "0");
        var codSunat = ObtenerValorLegacy(respuestaLegacy, "cod_sunat");
        var mensajeSunat = ObtenerValorLegacy(respuestaLegacy, "msj_sunat");
        var hashCpe = ObtenerValorLegacy(respuestaLegacy, "hash_cpe");
        var estadoResultado = ResolverEstadoResultadoSunat(flgRta, codSunat, rechazarCodigoSunatNoAceptado);
        var estadoSunatObjetivo = estadoResultado == EstadoResultadoSunat.Rechazado ? "RECHAZADO" : "PENDIENTE";
        var docuEstadoObjetivo = estadoResultado == EstadoResultadoSunat.Rechazado ? "RECHAZADO" : null;
        const string sqlActualizarDocumento = """
            DECLARE @EstadoFinal TABLE (EstadoSunat VARCHAR(30));

            ;WITH UltimoPendiente AS (
                SELECT TOP (1) d.DocuId
                FROM DocumentoVenta d
                WHERE d.TipoCodigo = @TipoCodigo
                  AND d.EstadoSunat IN ('PENDIENTE', 'RECHAZADO')
                  AND (
                        (@DocuId > 0 AND d.DocuId = @DocuId)
                        OR (@DocuId <= 0 AND @NotaId > 0 AND d.NotaId = @NotaId)
                      )
                ORDER BY CASE WHEN @DocuId > 0 AND d.DocuId = @DocuId THEN 0 ELSE 1 END,
                         CASE WHEN d.EstadoSunat = 'PENDIENTE' THEN 0 ELSE 1 END,
                         d.DocuId DESC
            )
            UPDATE d
            SET d.CodigoSunat = @CodigoSunat,
                d.MensajeSunat = @MensajeSunat,
                d.DocuHash = CASE WHEN NULLIF(@DocuHash, '') IS NULL THEN d.DocuHash ELSE @DocuHash END,
                d.EstadoSunat = CASE
                    WHEN d.EstadoSunat = 'RECHAZADO' AND @EstadoSunat = 'PENDIENTE' THEN 'RECHAZADO'
                    ELSE @EstadoSunat
                END,
                d.DocuEstado = CASE WHEN NULLIF(@DocuEstado, '') IS NULL THEN d.DocuEstado ELSE @DocuEstado END,
                d.DocuSubTotal = CASE WHEN @EstadoSunat = 'RECHAZADO' THEN 0 ELSE d.DocuSubTotal END,
                d.DocuIgv = CASE WHEN @EstadoSunat = 'RECHAZADO' THEN 0 ELSE d.DocuIgv END,
                d.DocuTotal = CASE WHEN @EstadoSunat = 'RECHAZADO' THEN 0 ELSE d.DocuTotal END,
                d.DocuSaldo = CASE WHEN @EstadoSunat = 'RECHAZADO' THEN 0 ELSE d.DocuSaldo END,
                d.DocuAdicional = CASE WHEN @EstadoSunat = 'RECHAZADO' THEN 0 ELSE d.DocuAdicional END,
                d.ICBPER = CASE WHEN @EstadoSunat = 'RECHAZADO' THEN 0 ELSE d.ICBPER END,
                d.Efectivo = CASE WHEN @EstadoSunat = 'RECHAZADO' THEN 0 ELSE d.Efectivo END,
                d.Deposito = CASE WHEN @EstadoSunat = 'RECHAZADO' THEN 0 ELSE d.Deposito END
            OUTPUT inserted.EstadoSunat INTO @EstadoFinal(EstadoSunat)
            FROM DocumentoVenta d
            INNER JOIN UltimoPendiente u ON u.DocuId = d.DocuId;

            IF @EstadoSunat = 'RECHAZADO' AND @NotaId > 0
            BEGIN
                UPDATE NotaPedido
                SET NotaEstado = 'RECHAZADO',
                    NotaSubtotal = 0,
                    NotaTotal = 0,
                    NotaAcuenta = 0,
                    NotaSaldo = 0,
                    NotaAdicional = 0,
                    NotaTarjeta = 0,
                    NotaPagar = 0,
                    Efectivo = 0,
                    Deposito = 0
                WHERE NotaId = @NotaId;
            END

            SELECT
                COUNT(1) AS FilasAfectadas,
                ISNULL(MAX(EstadoSunat), '') AS EstadoSunatFinal
            FROM @EstadoFinal;
            """;

        try
        {
            await using var con = new SqlConnection(connectionString);
            await con.OpenAsync(cancellationToken);
            await using var tx = await con.BeginTransactionAsync(cancellationToken);

            await using var cmd = new SqlCommand(sqlActualizarDocumento, con, (SqlTransaction)tx);
            cmd.Parameters.AddWithValue("@NotaId", notaId);
            cmd.Parameters.AddWithValue("@DocuId", docuId);
            cmd.Parameters.AddWithValue("@TipoCodigo", (tipoCodigo ?? string.Empty).Trim());
            cmd.Parameters.AddWithValue("@CodigoSunat", (object?)codSunat ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@MensajeSunat", (object?)mensajeSunat ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@DocuHash", (object?)hashCpe ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@EstadoSunat", estadoSunatObjetivo);
            cmd.Parameters.AddWithValue("@DocuEstado", (object?)docuEstadoObjetivo ?? DBNull.Value);

            var filasAfectadas = 0;
            var estadoSunatFinal = estadoSunatObjetivo;
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                if (await reader.ReadAsync(cancellationToken))
                {
                    filasAfectadas = reader["FilasAfectadas"] == DBNull.Value
                        ? 0
                        : Convert.ToInt32(reader["FilasAfectadas"], CultureInfo.InvariantCulture);

                    estadoSunatFinal = reader["EstadoSunatFinal"] == DBNull.Value
                        ? estadoSunatObjetivo
                        : reader["EstadoSunatFinal"].ToString() ?? estadoSunatObjetivo;
                }
            }
            if (filasAfectadas <= 0)
            {
                await tx.RollbackAsync(cancellationToken);
                return new
                {
                    ok = false,
                    mensaje = docuId > 0
                        ? $"No se encontró DocumentoVenta en estado PENDIENTE/RECHAZADO para DocuId={docuId}, TipoCodigo={tipoCodigo} ({descripcion})."
                        : $"No se encontró DocumentoVenta en estado PENDIENTE/RECHAZADO para NotaId={notaId}, TipoCodigo={tipoCodigo} ({descripcion}).",
                    accion_bd = "sin_documento_pendiente",
                    cod_sunat = codSunat,
                    msj_sunat = mensajeSunat
                };
            }

            await tx.CommitAsync(cancellationToken);

            var mantieneRechazado = estadoResultado != EstadoResultadoSunat.Rechazado
                && string.Equals(estadoSunatFinal, "RECHAZADO", StringComparison.OrdinalIgnoreCase);

            return new
            {
                ok = true,
                accion_bd = estadoResultado == EstadoResultadoSunat.Rechazado
                    ? "registrar_rechazo_documento"
                    : (mantieneRechazado ? "mantener_rechazado" : "mantener_pendiente"),
                estado_sunat = estadoSunatFinal,
                cod_sunat = codSunat,
                msj_sunat = mensajeSunat,
                mensaje = estadoResultado == EstadoResultadoSunat.Rechazado
                    ? "Se registró el documento como RECHAZADO sin alterar NotaEstado."
                    : (mantieneRechazado
                        ? "Se registró la respuesta SUNAT/OSE manteniendo el documento en estado RECHAZADO."
                        : "Se registró la respuesta SUNAT/OSE manteniendo el documento en estado PENDIENTE para reintento.")
            };
        }
        catch (Exception ex)
        {
            return new
            {
                ok = false,
                mensaje = $"No se pudo registrar el estado no aceptado en BD: {ex.Message}",
                cod_sunat = codSunat,
                msj_sunat = mensajeSunat
            };
        }
    }

    private async Task<object> RegistrarNotaCreditoEnBaseDatosAsync(
        EnviarFacturaRequest request,
        Dictionary<string, string>? respuestaLegacy,
        CancellationToken cancellationToken,
        bool revertirCajaFactura = false)
    {
        var codSunat = ObtenerValorLegacy(respuestaLegacy, "cod_sunat");
        if (!EsCodigoFacturaAceptado(codSunat))
        {
            return new
            {
                ok = false,
                mensaje = "No se actualizó BD porque SUNAT/OCE no devolvió aceptación de la nota de crédito."
            };
        }

        var mensajeSunat = ObtenerValorLegacy(respuestaLegacy, "msj_sunat");
        var hashCpe = ObtenerValorLegacy(respuestaLegacy, "hash_cpe");

        if (!string.IsNullOrWhiteSpace(request.LISTA_ORDEN_NC))
        {
            var registroDirecto = await RegistrarNotaCreditoAceptadaDirectaEnBdAsync(
                request,
                codSunat,
                mensajeSunat,
                hashCpe,
                cancellationToken);
            var okRegistroDirecto = string.Equals(
                ObtenerValorNormalizadoRespuesta(registroDirecto, "ok"),
                "true",
                StringComparison.OrdinalIgnoreCase);
            var estadoActualizado = okRegistroDirecto && await MarcarDocumentoModificadoComoAnuladoAsync(request, cancellationToken, revertirCajaFactura);

            return new
            {
                ok = okRegistroDirecto,
                accion_bd = "insertar_documentoventa_nc_directo",
                estado_documento_modificado = estadoActualizado,
                registro = registroDirecto,
                mensaje = okRegistroDirecto
                    ? estadoActualizado
                        ? "SUNAT/OCE aceptó la nota de crédito, se registró directo en DocumentoVenta y el documento modificado quedó ANULADO."
                        : "SUNAT/OCE aceptó la nota de crédito y se registró directo en DocumentoVenta."
                    : "SUNAT/OCE aceptó la nota de crédito, pero no se pudo registrar directo en DocumentoVenta."
            };
        }

        if (request.DOCU_ID.HasValue && request.DOCU_ID.Value > 0)
        {
            var docuIdEsNotaCredito = await EsDocumentoVentaTipoAsync(request.DOCU_ID.Value, "07", cancellationToken);
            if (docuIdEsNotaCredito)
            {
                var registroDirecto = await RegistrarDocumentoVentaEnviadoAsync(
                    request.NOTA_ID,
                    request.DOCU_ID,
                    "07",
                    codSunat,
                    mensajeSunat,
                    hashCpe,
                    cancellationToken,
                    "nota de crédito",
                    request.DOCU_PDF_URL ?? request.PdfUrl,
                    request.DOCU_XML_URL ?? request.XmlUrl,
                    request.DOCU_CDR_URL ?? request.CdrUrl);

                var okRegistroDirecto = string.Equals(
                    ObtenerValorNormalizadoRespuesta(registroDirecto, "ok"),
                    "true",
                    StringComparison.OrdinalIgnoreCase);
                var estadoActualizado = okRegistroDirecto && await MarcarDocumentoModificadoComoAnuladoAsync(request, cancellationToken, revertirCajaFactura);

                return new
                {
                    ok = okRegistroDirecto,
                    accion_bd = "actualizar_documentoventa_enviado_nc",
                    estado_documento_modificado = estadoActualizado,
                    registro = registroDirecto,
                    mensaje = okRegistroDirecto
                        ? (estadoActualizado
                            ? "SUNAT/OCE aceptó la nota de crédito, se actualizó DocumentoVenta a ENVIADO y el documento modificado quedó ANULADO."
                            : "SUNAT/OCE aceptó la nota de crédito y se actualizó DocumentoVenta a ENVIADO.")
                        : "SUNAT/OCE aceptó la nota de crédito, pero no se pudo actualizar DocumentoVenta."
                };
            }
        }

        if (request.DOCU_ID.HasValue && request.DOCU_ID.Value > 0)
        {
            try
            {
                var listaOrdenAuto = await ConstruirListaOrdenNotaCreditoDesdeBdAsync(
                    request,
                    codSunat,
                    mensajeSunat,
                    hashCpe,
                    cancellationToken);

                if (!string.IsNullOrWhiteSpace(listaOrdenAuto))
                {
                    var registroDirecto = await RegistrarNotaCreditoAceptadaDirectaEnBdAsync(
                        request,
                        codSunat,
                        mensajeSunat,
                        hashCpe,
                        cancellationToken);
                    var ok = string.Equals(
                        ObtenerValorNormalizadoRespuesta(registroDirecto, "ok"),
                        "true",
                        StringComparison.OrdinalIgnoreCase);
                    var estadoActualizado = ok && await MarcarDocumentoModificadoComoAnuladoAsync(request, cancellationToken, revertirCajaFactura);
                    return new
                    {
                        ok,
                        accion_bd = "insertar_documentoventa_nc_directo_auto",
                        estado_documento_modificado = estadoActualizado,
                        registro = registroDirecto,
                        mensaje = ok
                            ? estadoActualizado
                                ? "SUNAT/OCE aceptó la nota de crédito, se registró directo en DocumentoVenta y el documento modificado quedó ANULADO."
                                : "SUNAT/OCE aceptó la nota de crédito y se registró directo en DocumentoVenta."
                            : "SUNAT/OCE aceptó la nota de crédito, pero no se pudo registrar directo en DocumentoVenta."
                    };
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "No se pudo armar/registrar LISTA_ORDEN_NC automáticamente para DOCU_ID={DocuId}. Se intentará flujo de reenvío.",
                    request.DOCU_ID.Value);
            }
        }

        if (request.DOCU_ID.HasValue && request.DOCU_ID.Value > 0)
        {
            var registroDirecto = await RegistrarDocumentoVentaEnviadoAsync(
                request.NOTA_ID,
                request.DOCU_ID,
                "07",
                codSunat,
                mensajeSunat,
                hashCpe,
                cancellationToken,
                "nota de crédito",
                request.DOCU_PDF_URL ?? request.PdfUrl,
                request.DOCU_XML_URL ?? request.XmlUrl,
                request.DOCU_CDR_URL ?? request.CdrUrl);

            var okRegistroDirecto = string.Equals(
                ObtenerValorNormalizadoRespuesta(registroDirecto, "ok"),
                "true",
                StringComparison.OrdinalIgnoreCase);

            if (okRegistroDirecto)
            {
                var estadoActualizado = await MarcarDocumentoModificadoComoAnuladoAsync(request, cancellationToken, revertirCajaFactura);
                return new
                {
                    ok = true,
                    accion_bd = "actualizar_documentoventa_enviado_nc",
                    estado_documento_modificado = estadoActualizado,
                    registro = registroDirecto,
                    mensaje = estadoActualizado
                        ? "SUNAT/OCE aceptó la nota de crédito, se actualizó DocumentoVenta a ENVIADO y el documento modificado quedó ANULADO."
                        : "SUNAT/OCE aceptó la nota de crédito y se actualizó DocumentoVenta a ENVIADO."
                };
            }

            var registroNcDirecto = await RegistrarNotaCreditoAceptadaDirectaEnBdAsync(
                request,
                codSunat,
                mensajeSunat,
                hashCpe,
                cancellationToken);
            var okRegistroNcDirecto = string.Equals(
                ObtenerValorNormalizadoRespuesta(registroNcDirecto, "ok"),
                "true",
                StringComparison.OrdinalIgnoreCase);
            var estadoActualizadoDirecto = okRegistroNcDirecto && await MarcarDocumentoModificadoComoAnuladoAsync(request, cancellationToken, revertirCajaFactura);
            return new
            {
                ok = okRegistroNcDirecto,
                accion_bd = "insertar_documentoventa_nc_directo_fallback",
                estado_documento_modificado = estadoActualizadoDirecto,
                registro = registroNcDirecto,
                registro_previo = registroDirecto,
                mensaje = okRegistroNcDirecto
                    ? estadoActualizadoDirecto
                        ? "SUNAT/OCE aceptó la nota de crédito, se registró directo en DocumentoVenta y el documento modificado quedó ANULADO."
                        : "SUNAT/OCE aceptó la nota de crédito y se registró directo en DocumentoVenta."
                    : "SUNAT/OCE aceptó la nota de crédito, pero no se pudo registrar directo en DocumentoVenta."
            };
        }

        return new
        {
            ok = false,
            mensaje = "SUNAT/OCE aceptó la nota de crédito, pero no se registró en BD porque falta LISTA_ORDEN_NC o DOCU_ID."
        };
    }

    private async Task<object> RegistrarNotaCreditoAceptadaDirectaEnBdAsync(
        EnviarFacturaRequest request,
        string? codSunat,
        string? mensajeSunat,
        string? hashCpe,
        CancellationToken cancellationToken)
    {
        var origen = await ObtenerOrigenNotaCreditoDesdeBdAsync(request, cancellationToken);
        if (origen is null)
        {
            return new
            {
                ok = false,
                mensaje = "No se encontró el documento origen para registrar la nota de crédito."
            };
        }

        var (serieNc, numeroNc) = SepararSerieNumeroComprobante(request.NRO_COMPROBANTE);
        if (string.IsNullOrWhiteSpace(serieNc) || string.IsNullOrWhiteSpace(numeroNc))
        {
            return new
            {
                ok = false,
                mensaje = "No se pudo registrar la nota de crédito: NRO_COMPROBANTE debe tener formato SERIE-NUMERO."
            };
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return new
            {
                ok = false,
                mensaje = "No se encontró la cadena de conexión para registrar la nota de crédito."
            };
        }

        var fechaEmision = DateTime.TryParseExact(
            request.FECHA_DOCUMENTO?.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var fechaTmp)
            ? fechaTmp.Date
            : ObtenerAhoraCpe().Date;
        var fechaPago = ObtenerFechaVencimientoDocumento(request, fechaEmision);
        var subTotal = request.SUB_TOTAL ?? origen.SubTotal;
        var igv = request.TOTAL_IGV ?? origen.Igv;
        var total = request.TOTAL ?? origen.Total;
        var gravada = request.TOTAL_GRAVADAS ?? (subTotal > 0m ? subTotal : origen.Gravada);
        var descuento = request.TOTAL_DESCUENTO ?? origen.Descuento;
        var icbper = request.TOTAL_ICBPER ?? origen.Icbper;
        var concepto = string.IsNullOrWhiteSpace(request.DESCRIPCION_MOTIVO)
            ? DocuConceptoNotaCreditoDefault
            : request.DESCRIPCION_MOTIVO!.Trim();
        if (concepto.Length > 80)
        {
            concepto = concepto[..80];
        }

        var referencia = string.IsNullOrWhiteSpace(request.NRO_DOCUMENTO_MODIFICA)
            ? $"{origen.Serie}-{origen.Numero}"
            : request.NRO_DOCUMENTO_MODIFICA!.Trim();
        var formaPago = string.IsNullOrWhiteSpace(request.FORMA_PAGO)
            ? (string.IsNullOrWhiteSpace(origen.FormaPago) ? "Contado" : origen.FormaPago)
            : request.FORMA_PAGO!.Trim();
        var efectivo = origen.Efectivo > 0m ? -origen.Efectivo : origen.Efectivo;
        var deposito = origen.Deposito > 0m ? -origen.Deposito : origen.Deposito;
        var clienteRuc = origen.ClienteRuc;
        var clienteDni = origen.ClienteDni;
        if (!string.IsNullOrWhiteSpace(request.NRO_DOCUMENTO_CLIENTE))
        {
            var tipoDocCliente = (request.TIPO_DOCUMENTO_CLIENTE ?? string.Empty).Trim();
            if (tipoDocCliente == "6")
            {
                clienteRuc = request.NRO_DOCUMENTO_CLIENTE.Trim();
                clienteDni = string.Empty;
            }
            else if (tipoDocCliente == "1")
            {
                clienteDni = request.NRO_DOCUMENTO_CLIENTE.Trim();
                clienteRuc = string.Empty;
            }
        }

        const string sqlCabecera = """
            DECLARE @DocuIdExistente numeric(38, 0);

            SELECT TOP (1) @DocuIdExistente = d.DocuId
            FROM DocumentoVenta d WITH (UPDLOCK, HOLDLOCK)
            WHERE d.TipoCodigo = '07'
              AND LTRIM(RTRIM(ISNULL(d.DocuSerie, ''))) = @DocuSerie
              AND LTRIM(RTRIM(ISNULL(d.DocuNumero, ''))) = @DocuNumero
              AND (@CompaniaId <= 0 OR d.CompaniaId = @CompaniaId)
            ORDER BY d.DocuId DESC;

            IF @DocuIdExistente IS NOT NULL
            BEGIN
                UPDATE DocumentoVenta
                SET NotaId = @NotaId,
                    ClienteId = @ClienteId,
                    DocuEmision = @DocuEmision,
                    DocuCondicion = 'ALCONTADO',
                    DocuLetras = @TotalLetras,
                    DocuSubTotal = @SubTotal,
                    DocuIgv = @Igv,
                    DocuTotal = @Total,
                    DocuSaldo = 0,
                    DocuUsuario = @Usuario,
                    DocuEstado = 'EMITIDO',
                    DocuAdicional = 0,
                    DocuAsociado = @DocuAsociado,
                    DocuConcepto = @Concepto,
                    DocuOperacion = @DocuOperacion,
                    DocuTransaccion = @DocuTransaccion,
                    DocuNroGuia = @NroReferencia,
                    DocuHash = CASE WHEN NULLIF(@DocuHash, '') IS NULL THEN DocuHash ELSE @DocuHash END,
                    EstadoSunat = 'ENVIADO',
                    ICBPER = @Icbper,
                    CodigoSunat = @CodigoSunat,
                    MensajeSunat = @MensajeSunat,
                    FormaPago = @FormaPago,
                    EntidadBancaria = @EntidadBancaria,
                    NroOperacion = @NroOperacion,
                    Efectivo = @Efectivo,
                    Deposito = @Deposito
                WHERE DocuId = @DocuIdExistente;

                SELECT @DocuIdExistente AS DocuId, CAST(0 AS bit) AS Insertado;
                RETURN;
            END;

            DECLARE @Nuevo TABLE (DocuId numeric(38, 0));

            INSERT INTO DocumentoVenta
            (
                CompaniaId, NotaId, DocuDocumento, DocuNumero, ClienteId, DocuRegistro,
                DocuEmision, DocuCondicion, DocuLetras, DocuSubTotal, DocuIgv, DocuTotal,
                DocuSaldo, DocuUsuario, DocuEstado, DocuSerie, TipoCodigo, DocuAdicional,
                DocuAsociado, DocuConcepto, DocuOperacion, DocuTransaccion, DocuNroGuia, DocuHash, EstadoSunat, ICBPER,
                CodigoSunat, MensajeSunat,
                FormaPago, EntidadBancaria, NroOperacion, Efectivo, Deposito
            )
            OUTPUT INSERTED.DocuId INTO @Nuevo
            VALUES
            (
                @CompaniaId, @NotaId, 'NOTA DE CREDITO', @DocuNumero, @ClienteId, GETDATE(),
                @DocuEmision, 'ALCONTADO', @TotalLetras, @SubTotal, @Igv, @Total,
                0, @Usuario, 'EMITIDO', @DocuSerie, '07', 0,
                @DocuAsociado, @Concepto, @DocuOperacion, @DocuTransaccion, @NroReferencia, @DocuHash, 'ENVIADO', @Icbper,
                @CodigoSunat, @MensajeSunat,
                @FormaPago, @EntidadBancaria, @NroOperacion, @Efectivo, @Deposito
            );

            SELECT TOP (1) DocuId, CAST(1 AS bit) AS Insertado FROM @Nuevo;
            """;

        const string sqlEliminarDetalle = "DELETE FROM DetalleDocumento WHERE DocuId = @DocuId;";

        const string sqlInsertarDetalle = """
            DECLARE @IdProducto numeric(20, 0) = NULLIF(@IdProductoInput, 0);

            IF @IdProducto IS NULL
            BEGIN
                SELECT TOP (1) @IdProducto = IdProducto
                FROM Producto
                WHERE NULLIF(LTRIM(RTRIM(ISNULL(ProductoCodigo, ''))), '') = NULLIF(@CodigoProducto, '');
            END;

            INSERT INTO DetalleDocumento
            (
                DocuId, IdProducto, DetalleCantidad, DetallPrecio, DetalleImporte,
                DetalleNotaId, DetalleUM, ValorUM
            )
            VALUES
            (
                @DocuId, @IdProducto, @Cantidad, @Precio, @Importe,
                NULLIF(@DetalleNotaId, 0), @UnidadMedida, @ValorUM
            );
            """;

        const string sqlRelacionOrigen = """
            UPDATE DocumentoVenta
            SET DocuAsociado = CONVERT(VARCHAR(30), @DocuIdNc)
            WHERE DocuId = @DocuIdOrigen;
            """;

        try
        {
            await using var con = new SqlConnection(connectionString);
            await con.OpenAsync(cancellationToken);
            await using var tx = await con.BeginTransactionAsync(cancellationToken);

            await using var cmd = new SqlCommand(sqlCabecera, con, (SqlTransaction)tx);
            cmd.Parameters.AddWithValue("@CompaniaId", origen.CompaniaId);
            cmd.Parameters.AddWithValue("@NotaId", origen.NotaId > 0 ? (object)origen.NotaId : DBNull.Value);
            cmd.Parameters.AddWithValue("@ClienteId", origen.ClienteId);
            cmd.Parameters.AddWithValue("@DocuEmision", fechaEmision);
            cmd.Parameters.AddWithValue("@TotalLetras", (object?)request.TOTAL_LETRAS?.Trim() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@SubTotal", subTotal);
            cmd.Parameters.AddWithValue("@Igv", igv);
            cmd.Parameters.AddWithValue("@Total", total);
            cmd.Parameters.AddWithValue("@Usuario", string.IsNullOrWhiteSpace(request.USUARIO) ? origen.Usuario : request.USUARIO!.Trim());
            cmd.Parameters.AddWithValue("@DocuSerie", serieNc.Trim());
            cmd.Parameters.AddWithValue("@DocuNumero", numeroNc.Trim());
            cmd.Parameters.AddWithValue("@DocuAsociado", origen.DocuId.ToString(CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("@Concepto", concepto);
            cmd.Parameters.AddWithValue("@DocuOperacion", origen.Operacion);
            cmd.Parameters.AddWithValue("@DocuTransaccion", origen.Transaccion);
            cmd.Parameters.AddWithValue("@NroReferencia", referencia);
            cmd.Parameters.AddWithValue("@DocuHash", (object?)hashCpe ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Icbper", icbper);
            cmd.Parameters.AddWithValue("@CodigoSunat", (object?)codSunat ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@MensajeSunat", (object?)mensajeSunat ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@Gravada", gravada);
            cmd.Parameters.AddWithValue("@Descuento", descuento);
            cmd.Parameters.AddWithValue("@FormaPago", formaPago);
            cmd.Parameters.AddWithValue("@EntidadBancaria", origen.EntidadBancaria);
            cmd.Parameters.AddWithValue("@NroOperacion", origen.NroOperacion);
            cmd.Parameters.AddWithValue("@Efectivo", efectivo);
            cmd.Parameters.AddWithValue("@Deposito", deposito);
            cmd.Parameters.AddWithValue("@ClienteRazon", string.IsNullOrWhiteSpace(request.RAZON_SOCIAL_CLIENTE) ? origen.ClienteRazon : request.RAZON_SOCIAL_CLIENTE!.Trim());
            cmd.Parameters.AddWithValue("@ClienteRuc", clienteRuc);
            cmd.Parameters.AddWithValue("@ClienteDni", clienteDni);
            cmd.Parameters.AddWithValue("@DireccionFiscal", string.IsNullOrWhiteSpace(request.DIRECCION_CLIENTE) ? origen.DireccionFiscal : request.DIRECCION_CLIENTE!.Trim());
            cmd.Parameters.AddWithValue("@DocuPdfUrl", NormalizarUrlDocumento(request.DOCU_PDF_URL ?? request.PdfUrl));
            cmd.Parameters.AddWithValue("@DocuXmlUrl", NormalizarUrlDocumento(request.DOCU_XML_URL ?? request.XmlUrl));
            cmd.Parameters.AddWithValue("@DocuCdrUrl", NormalizarUrlDocumento(request.DOCU_CDR_URL ?? request.CdrUrl));

            long docuId;
            bool insertado;
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                if (!await reader.ReadAsync(cancellationToken))
                {
                    await tx.RollbackAsync(cancellationToken);
                    return new
                    {
                        ok = false,
                        mensaje = "No se pudo obtener el DocuId de la nota de crédito registrada."
                    };
                }

                docuId = Convert.ToInt64(reader["DocuId"], CultureInfo.InvariantCulture);
                insertado = reader["Insertado"] != DBNull.Value && Convert.ToBoolean(reader["Insertado"], CultureInfo.InvariantCulture);
            }

            await GuardarDocumentoVentaCpeWebAsync(
                con,
                (SqlTransaction)tx,
                docuId,
                string.IsNullOrWhiteSpace(request.RAZON_SOCIAL_CLIENTE) ? origen.ClienteRazon : request.RAZON_SOCIAL_CLIENTE!.Trim(),
                clienteRuc,
                clienteDni,
                string.IsNullOrWhiteSpace(request.DIRECCION_CLIENTE) ? origen.DireccionFiscal : request.DIRECCION_CLIENTE!.Trim(),
                NormalizarUrlDocumentoTexto(request.DOCU_PDF_URL ?? request.PdfUrl),
                NormalizarUrlDocumentoTexto(request.DOCU_XML_URL ?? request.XmlUrl),
                NormalizarUrlDocumentoTexto(request.DOCU_CDR_URL ?? request.CdrUrl),
                cancellationToken: cancellationToken);

            await ActualizarDocuFechaPagoSiExisteAsync(con, (SqlTransaction)tx, docuId, fechaPago, cancellationToken);

            await using (var cmdEliminarDetalle = new SqlCommand(sqlEliminarDetalle, con, (SqlTransaction)tx))
            {
                cmdEliminarDetalle.Parameters.AddWithValue("@DocuId", docuId);
                await cmdEliminarDetalle.ExecuteNonQueryAsync(cancellationToken);
            }

            var detallesRequest = (request.detalle ?? new List<EnviarFacturaDetalleRequest>())
                .Where(x => x is not null)
                .ToList();
            if (detallesRequest.Count > 0)
            {
                foreach (var item in detallesRequest)
                {
                    await using var cmdDetalle = new SqlCommand(sqlInsertarDetalle, con, (SqlTransaction)tx);
                    cmdDetalle.Parameters.AddWithValue("@DocuId", docuId);
                    cmdDetalle.Parameters.AddWithValue("@IdProductoInput", 0L);
                    cmdDetalle.Parameters.AddWithValue("@CodigoProducto", (object?)item.codigo?.Trim() ?? DBNull.Value);
                    cmdDetalle.Parameters.AddWithValue("@Cantidad", item.cantidad ?? 0m);
                    cmdDetalle.Parameters.AddWithValue("@Precio", item.precio ?? 0m);
                    cmdDetalle.Parameters.AddWithValue("@Importe", item.importe ?? 0m);
                    cmdDetalle.Parameters.AddWithValue("@DetalleNotaId", 0L);
                    cmdDetalle.Parameters.AddWithValue("@UnidadMedida", (object?)item.unidadMedida?.Trim() ?? DBNull.Value);
                    cmdDetalle.Parameters.AddWithValue("@ValorUM", 1m);
                    await cmdDetalle.ExecuteNonQueryAsync(cancellationToken);
                }
            }
            else
            {
                foreach (var item in origen.Detalles)
                {
                    await using var cmdDetalle = new SqlCommand(sqlInsertarDetalle, con, (SqlTransaction)tx);
                    cmdDetalle.Parameters.AddWithValue("@DocuId", docuId);
                    cmdDetalle.Parameters.AddWithValue("@IdProductoInput", item.IdProducto);
                    cmdDetalle.Parameters.AddWithValue("@CodigoProducto", DBNull.Value);
                    cmdDetalle.Parameters.AddWithValue("@Cantidad", item.Cantidad);
                    cmdDetalle.Parameters.AddWithValue("@Precio", item.Precio);
                    cmdDetalle.Parameters.AddWithValue("@Importe", item.Importe);
                    cmdDetalle.Parameters.AddWithValue("@DetalleNotaId", item.DetalleNotaId);
                    cmdDetalle.Parameters.AddWithValue("@UnidadMedida", item.Um);
                    cmdDetalle.Parameters.AddWithValue("@ValorUM", item.ValorUm);
                    await cmdDetalle.ExecuteNonQueryAsync(cancellationToken);
                }
            }

            await using (var cmdRelacion = new SqlCommand(sqlRelacionOrigen, con, (SqlTransaction)tx))
            {
                cmdRelacion.Parameters.AddWithValue("@DocuIdNc", docuId);
                cmdRelacion.Parameters.AddWithValue("@DocuIdOrigen", origen.DocuId);
                await cmdRelacion.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);

            return new
            {
                ok = true,
                accion_bd = insertado ? "insertar_documentoventa_nc_directo" : "actualizar_documentoventa_nc_directo",
                docu_id = docuId,
                nota_id = origen.NotaId > 0 ? origen.NotaId : (long?)null,
                nro_comprobante = $"{serieNc}-{numeroNc}",
                fecha_vencimiento = fechaPago?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
                fechaPago = fechaPago?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
                pdf_url = request.DOCU_PDF_URL ?? request.PdfUrl ?? string.Empty,
                xml_url = request.DOCU_XML_URL ?? request.XmlUrl ?? string.Empty,
                cdr_url = request.DOCU_CDR_URL ?? request.CdrUrl ?? string.Empty,
                estado_sunat = "ENVIADO",
                cod_sunat = codSunat,
                msj_sunat = mensajeSunat,
                mensaje = insertado
                    ? "Nota de crédito registrada directo en DocumentoVenta."
                    : "Nota de crédito actualizada directo en DocumentoVenta."
            };
        }
        catch (Exception ex)
        {
            return new
            {
                ok = false,
                mensaje = $"No se pudo registrar la nota de crédito directo en BD: {ex.Message}",
                cod_sunat = codSunat,
                msj_sunat = mensajeSunat
            };
        }
    }

    private async Task<string?> ValidarReversaCajaFacturaAsync(long docuId, CancellationToken cancellationToken)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        await using var con = new SqlConnection(connectionString);
        await using var cmd = new SqlCommand("""
            IF OBJECT_ID(N'dbo.uspRevertirCajaFacturaWEB', N'P') IS NULL
            BEGIN SELECT 'FALTA_PROCEDIMIENTO'; RETURN; END;
            IF EXISTS (SELECT 1 FROM DocumentoVenta d JOIN NotaPedido n ON n.NotaId = d.NotaId
                       WHERE d.DocuId = @DocuId AND d.TipoCodigo = '01') SELECT 'OK';
            ELSE SELECT 'SIN_FACTURA';
            """, con);
        cmd.Parameters.AddWithValue("@DocuId", docuId);
        await con.OpenAsync(cancellationToken);
        var resultado = (await cmd.ExecuteScalarAsync(cancellationToken))?.ToString();
        return resultado switch
        {
            "FALTA_PROCEDIMIENTO" => "Falta instalar la versión actualizada del procedimiento web de caja. No se envió la nota de crédito.",
            "SIN_FACTURA" => "No se encontró la factura y su nota para validar la caja. No se envió la nota de crédito.",
            "OK" => null,
            _ => "No se pudo validar la reversa de caja. No se envió la nota de crédito."
        };
    }

    private async Task<bool> MarcarDocumentoModificadoComoAnuladoAsync(
        EnviarFacturaRequest request,
        CancellationToken cancellationToken,
        bool revertirCajaFactura)
    {
        if (!string.Equals((request.COD_TIPO_MOTIVO ?? string.Empty).Trim(), "01", StringComparison.Ordinal))
        {
            return false;
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return false;
        }

        var (serieRef, numeroRef) = SepararSerieNumeroComprobante(request.NRO_DOCUMENTO_MODIFICA);
        if ((!request.DOCU_ID.HasValue || request.DOCU_ID.Value <= 0) &&
            (string.IsNullOrWhiteSpace(serieRef) || string.IsNullOrWhiteSpace(numeroRef)))
        {
            return false;
        }

        const string sql = """
            SET XACT_ABORT ON;
            BEGIN TRY
            BEGIN TRANSACTION;
            DECLARE @DocuIdAfectado BIGINT;

            SELECT TOP (1)
                @DocuIdAfectado = d.DocuId
            FROM DocumentoVenta d
            WHERE d.TipoCodigo IN ('01', '03')
              AND (@CompaniaId <= 0 OR d.CompaniaId = @CompaniaId)
              AND (
                    (@DocuId > 0 AND d.DocuId = @DocuId)
                    OR (@SerieRef <> '' AND @NumeroRef <> '' AND LTRIM(RTRIM(d.DocuSerie)) = @SerieRef AND LTRIM(RTRIM(d.DocuNumero)) = @NumeroRef)
                  )
            ORDER BY CASE
                        WHEN @DocuId > 0 AND d.DocuId = @DocuId THEN 0
                        ELSE 1
                     END,
                     d.DocuId DESC;

            IF @DocuIdAfectado IS NOT NULL
            BEGIN
                UPDATE DocumentoVenta
                SET DocuEstado = 'ANULADO',
                    EstadoSunat = CASE WHEN TipoCodigo = '03' THEN 'BAJA' ELSE 'ANULADO' END
                WHERE DocuId = @DocuIdAfectado
                  AND (
                        ISNULL(LTRIM(RTRIM(DocuEstado)), '') <> 'ANULADO'
                        OR ISNULL(LTRIM(RTRIM(EstadoSunat)), '') <>
                            CASE WHEN TipoCodigo = '03' THEN 'BAJA' ELSE 'ANULADO' END
                      );

                UPDATE n
                SET NotaEstado = 'ANULADO'
                FROM NotaPedido n
                INNER JOIN DocumentoVenta d ON d.NotaId = n.NotaId
                WHERE d.DocuId = @DocuIdAfectado
                  AND ISNULL(LTRIM(RTRIM(n.NotaEstado)), '') <> 'ANULADO';

                IF @RevertirCaja = 1 AND EXISTS (SELECT 1 FROM DocumentoVenta WHERE DocuId = @DocuIdAfectado AND TipoCodigo = '01')
                    EXEC dbo.uspRevertirCajaFacturaWEB @DocuIdAfectado, @UsuarioId;
            END

            COMMIT TRANSACTION;
            SELECT ISNULL(@DocuIdAfectado, 0);
            END TRY
            BEGIN CATCH
                IF @@TRANCOUNT > 0 ROLLBACK TRANSACTION;
                DECLARE @Error nvarchar(4000) = ERROR_MESSAGE();
                RAISERROR(@Error, 16, 1);
            END CATCH;
            """;

        try
        {
            await using var con = new SqlConnection(connectionString);
            await using var cmd = new SqlCommand(sql, con);
            cmd.Parameters.AddWithValue("@DocuId", request.DOCU_ID ?? 0L);
            cmd.Parameters.AddWithValue("@CompaniaId", request.COMPANIA_ID ?? 0);
            cmd.Parameters.AddWithValue("@SerieRef", serieRef);
            cmd.Parameters.AddWithValue("@NumeroRef", numeroRef);
            cmd.Parameters.AddWithValue("@UsuarioId", int.TryParse(User.FindFirstValue("userId"), out var usuarioId) ? usuarioId : 0);
            cmd.Parameters.Add("@RevertirCaja", SqlDbType.Bit).Value = revertirCajaFactura;

            await con.OpenAsync(cancellationToken);
            var value = await cmd.ExecuteScalarAsync(cancellationToken);
            var docuIdAfectado = value == null || value == DBNull.Value ? 0L : Convert.ToInt64(value, CultureInfo.InvariantCulture);
            return docuIdAfectado > 0;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "No se pudo marcar como ANULADO el documento modificado de la NC. DOCU_ID={DocuId}, NRO_DOCUMENTO_MODIFICA={NroDocumentoModifica}",
                request.DOCU_ID,
                request.NRO_DOCUMENTO_MODIFICA);
            return false;
        }
    }

   private async Task<object> EjecutarEnvioNotaCreditoAsync(
    EnviarFacturaRequest requestNotaCredito,
    int tipoProceso,
    CancellationToken cancellationToken,
    bool revertirCajaFactura = false)
{
        var rutaPfxNormalizada = ResolverRutaPfx(requestNotaCredito.RUTA_PFX ?? string.Empty);
        var errorCertificado = CrearRespuestaCertificadoInvalidoSiCorresponde(requestNotaCredito.RUTA_PFX, rutaPfxNormalizada);
        if (errorCertificado is not null)
        {
            return NormalizarRespuestaFactura(errorCertificado);
        }

        var notaCredito = MapearNotaCreditoLegacy(requestNotaCredito, tipoProceso, rutaPfxNormalizada);
        var respuestaLegacy = ObtenerRespuestaLegacyForzadaSiCorresponde("credito/enviar")
            ?? _cpeGateway.Envio(notaCredito);

        var flgRta = ObtenerValorLegacy(respuestaLegacy, "flg_rta", "0");
        var codSunat = ObtenerValorLegacy(respuestaLegacy, "cod_sunat");
        var aceptadoSunat = string.Equals(flgRta, "1", StringComparison.Ordinal) && EsCodigoFacturaAceptado(codSunat);

        object? registroBd;
        if (aceptadoSunat)
        {
            registroBd = await RegistrarNotaCreditoEnBaseDatosAsync(requestNotaCredito, respuestaLegacy, cancellationToken, revertirCajaFactura);
        }
        else if (string.Equals(flgRta, "1", StringComparison.Ordinal))
        {
            registroBd = await RegistrarResultadoNoAceptadoDocumentoVentaAsync(
                requestNotaCredito,
                tipoCodigo: "07",
                respuestaLegacy,
                cancellationToken,
                descripcionDocumento: "nota de crédito");
        }
        else
        {
            registroBd = await RegistrarResultadoNoAceptadoDocumentoVentaAsync(
                requestNotaCredito,
                tipoCodigo: "07",
                respuestaLegacy,
                cancellationToken,
                descripcionDocumento: "nota de crédito");
        }

        return NormalizarRespuestaFactura(respuestaLegacy, registroBd: registroBd);
    }

    private async Task<object> EjecutarEnvioFacturaAsync(
        EnviarFacturaRequest requestFactura,
        int tipoProceso,
        CancellationToken cancellationToken,
        bool desdeCrearOrden = false,
        bool subirArchivosCpe = false,
        bool registrarDocumentoVentaSiNoExiste = false)
    {
        var rutaPfxNormalizada = ResolverRutaPfx(requestFactura.RUTA_PFX ?? string.Empty);
        var errorCertificado = CrearRespuestaCertificadoInvalidoSiCorresponde(requestFactura.RUTA_PFX, rutaPfxNormalizada);
        if (errorCertificado is not null)
        {
            return NormalizarRespuestaFactura(errorCertificado);
        }

        var factura = MapearFacturaLegacy(requestFactura, tipoProceso, rutaPfxNormalizada);

        foreach (var d in factura.detalle)
        {
            _logger.LogInformation("FACTURA ANTES OSE ITEM={Item} UM={UM}", d.ITEM, d.UNIDAD_MEDIDA);
        }

        var respuestaLegacy = ObtenerRespuestaLegacyForzadaSiCorresponde("factura/enviar")
            ?? _cpeGateway.Envio(factura);

        var flgRta = ObtenerValorLegacy(respuestaLegacy, "flg_rta", "0");
        var codSunat = ObtenerValorLegacy(respuestaLegacy, "cod_sunat");
        var aceptadoSunat = string.Equals(flgRta, "1", StringComparison.Ordinal) && EsCodigoFacturaAceptado(codSunat);

        object? registroBd;
        if (aceptadoSunat)
        {
            if (subirArchivosCpe)
            {
                try
                {
                    await AdjuntarUrlsArchivosCpeAsync(requestFactura, respuestaLegacy, tipoProceso, cancellationToken);
                }
                catch (Exception ex)
                {
                    requestFactura.ErrorArchivosCpe = ex.Message;
                    _logger.LogWarning(ex, "OSE aceptó la factura, pero falló la subida de XML/CDR al storage.");
                }
            }

            registroBd = await RegistrarFacturaEnBaseDatosAsync(
                requestFactura,
                respuestaLegacy,
                cancellationToken,
                registrarDocumentoVentaSiNoExiste);
        }
        else if (string.Equals(flgRta, "1", StringComparison.Ordinal))
        {
            registroBd = await RegistrarResultadoNoAceptadoDocumentoVentaAsync(
                requestFactura,
                tipoCodigo: "01",
                respuestaLegacy,
                cancellationToken,
                rechazarCodigoSunatNoAceptado: desdeCrearOrden);
        }
        else
        {
            registroBd = await RegistrarResultadoNoAceptadoDocumentoVentaAsync(
                requestFactura,
                tipoCodigo: "01",
                respuestaLegacy,
                cancellationToken,
                rechazarCodigoSunatNoAceptado: desdeCrearOrden);
        }

        return NormalizarRespuestaFactura(respuestaLegacy, registroBd: registroBd);
    }

    private async Task<object> EjecutarEnvioBoletaAsync(
        EnviarFacturaRequest requestBoleta,
        int tipoProceso,
        CancellationToken cancellationToken)
    {
        var rutaPfxNormalizada = ResolverRutaPfx(requestBoleta.RUTA_PFX ?? string.Empty);
        var errorCertificado = CrearRespuestaCertificadoInvalidoSiCorresponde(requestBoleta.RUTA_PFX, rutaPfxNormalizada);
        if (errorCertificado is not null)
        {
            return NormalizarRespuestaFactura(errorCertificado);
        }

        var boleta = MapearBoletaLegacy(requestBoleta, tipoProceso, rutaPfxNormalizada);
        var respuestaLegacy = ObtenerRespuestaLegacyForzadaSiCorresponde("boleta/enviar")
            ?? _cpeGateway.Envio(boleta);

        var flgRta = ObtenerValorLegacy(respuestaLegacy, "flg_rta", "0");
        var codSunat = ObtenerValorLegacy(respuestaLegacy, "cod_sunat");
        var aceptadoSunat = string.Equals(flgRta, "1", StringComparison.Ordinal) && EsCodigoFacturaAceptado(codSunat);

        object? registroBd;
        if (aceptadoSunat)
        {
            registroBd = await RegistrarBoletaEnBaseDatosAsync(requestBoleta, respuestaLegacy, cancellationToken);
        }
        else if (string.Equals(flgRta, "1", StringComparison.Ordinal))
        {
            registroBd = await RegistrarResultadoNoAceptadoDocumentoVentaAsync(
                requestBoleta,
                tipoCodigo: "03",
                respuestaLegacy,
                cancellationToken);
        }
        else
        {
            registroBd = await RegistrarResultadoNoAceptadoDocumentoVentaAsync(
                requestBoleta,
                tipoCodigo: "03",
                respuestaLegacy,
                cancellationToken);
        }

        return NormalizarRespuestaFactura(respuestaLegacy, registroBd: registroBd);
    }

    private async Task<object> IntentarEmitirFacturaDesdeOrdenAsync(
        NotaPedido nota,
        IReadOnlyList<DetalleNota> detalles,
        string? resultadoRegistro,
        CancellationToken cancellationToken)
    {
        if (!EsFactura(nota.NotaDocu))
        {
            return CrearRespuestaFacturaPendiente("La orden registrada no corresponde a una FACTURA.");
        }

        try
        {
            var notaId = ExtraerNotaIdDeRegistro(resultadoRegistro) ?? (nota.NotaId > 0 ? nota.NotaId : null);
            var numeroComprobante = ResolverNumeroComprobanteDesdeRegistro(resultadoRegistro, nota.NotaNumero);
            if (!notaId.HasValue || notaId.Value <= 0)
            {
                _logger.LogWarning("No se pudo determinar NotaId para emitir la factura automaticamente. Resultado registro: {Resultado}", resultadoRegistro);
                return CrearRespuestaFacturaPendiente("La orden se registró, pero no se pudo determinar el NotaId para emitir la factura.");
            }

            var requestFactura = await ConstruirRequestFacturaDesdeOrdenAsync(nota, detalles, notaId.Value, numeroComprobante, cancellationToken);
            if (requestFactura is null)
            {
                return CrearRespuestaFacturaPendiente("La orden se registró, pero no se pudo completar la informacion necesaria para emitir la factura.");
            }

            requestFactura = NormalizarRequestFactura(requestFactura);
            var errores = ValidarRequestFactura(requestFactura);
            if (errores.Count > 0)
            {
                _logger.LogWarning(
                    "La orden FACTURA {NotaId} se registro pero no se emitio automaticamente por datos faltantes: {Errores}",
                    notaId.Value,
                    string.Join(" | ", errores));
                return CrearRespuestaFacturaPendiente("La orden se registró, pero faltan datos para emitir la factura: " + string.Join(" | ", errores));
            }

            var tipoProceso = ParseTipoProceso(requestFactura.TIPO_PROCESO);
            if (!tipoProceso.HasValue || tipoProceso.Value < 1 || tipoProceso.Value > 3)
            {
                _logger.LogWarning("La orden FACTURA {NotaId} se registro pero no se emitio automaticamente por TIPO_PROCESO invalido.", notaId.Value);
                return CrearRespuestaFacturaPendiente("La orden se registró, pero el TIPO_PROCESO configurado es inválido para emitir la factura.");
            }

            if (ForzarRechazoRealFacturaSoloCrearOrden)
            {
                AplicarErrorRealForzadoFacturaCrearOrden(requestFactura);
            }

            var respuesta = await EjecutarEnvioFacturaAsync(
                requestFactura,
                tipoProceso.Value,
                cancellationToken,
                desdeCrearOrden: true,
                subirArchivosCpe: true);
            var respuestaJson = JsonSerializer.Serialize(respuesta);
            _logger.LogInformation("Resultado de emision automatica de FACTURA para NotaId {NotaId}: {Respuesta}", notaId.Value, respuestaJson);
            return respuesta;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "La orden FACTURA se registro, pero la emision automatica fallo y quedo pendiente para reintento.");
            return CrearRespuestaFacturaPendiente("La orden se registró, pero la emisión automática al OCE/SUNAT falló: " + ex.Message);
        }
    }

    private async Task<EnviarFacturaRequest?> ConstruirRequestFacturaDesdeOrdenAsync(
        NotaPedido nota,
        IReadOnlyList<DetalleNota> detalles,
        long notaId,
        string numeroComprobante,
        CancellationToken cancellationToken)
    {
        if (!nota.CompaniaId.HasValue || nota.CompaniaId.Value <= 0)
        {
            _logger.LogWarning("La orden FACTURA {NotaId} no tiene CompaniaId valido para emitir.", notaId);
            return null;
        }

        if (!nota.ClienteId.HasValue || nota.ClienteId.Value <= 0)
        {
            _logger.LogWarning("La orden FACTURA {NotaId} no tiene ClienteId valido para emitir.", notaId);
            return null;
        }

        var companias = await _companias.ListarAsync(page: 1, pageSize: 1000, cancellationToken: cancellationToken);
        var compania = companias.FirstOrDefault(x => x.CompaniaId == nota.CompaniaId.Value);
        if (compania is null)
        {
            _logger.LogWarning("No se encontro la compania {CompaniaId} para emitir la FACTURA {NotaId}.", nota.CompaniaId.Value, notaId);
            return null;
        }

        var cliente = await _clientes.ObtenerPorIdAsync(nota.ClienteId.Value, cancellationToken);
        if (cliente is null)
        {
            _logger.LogWarning("No se encontro el cliente {ClienteId} para emitir la FACTURA {NotaId}.", nota.ClienteId.Value, notaId);
            return null;
        }

        var credenciales = AplicarFallbackCredencialesSunat(
            await _mediator.ObtenerCredencialesSunatAsync(nota.CompaniaId.Value, cancellationToken));
        if (!TieneCredencialesSunatMinimas(credenciales))
        {
            _logger.LogWarning("No hay credenciales SUNAT/OSE completas para la compania {CompaniaId}. La FACTURA {NotaId} quedo pendiente.", nota.CompaniaId.Value, notaId);
            return null;
        }
        var credencialesCpe = credenciales!;

        var tipoProceso = ResolverTipoProcesoDesdeCredenciales(credencialesCpe);
        var ubigeoEmpresa = await ObtenerUbigeoAsync(compania.CompaniaCodigoUBG, cancellationToken);
        var ubigeoCliente = ubigeoEmpresa;

        var lineas = await _lineas.ListarAsync(page: 1, pageSize: 5000, cancellationToken: cancellationToken);
        var lineasPorId = lineas
            .Where(x => !string.IsNullOrWhiteSpace(x.Id))
            .Select(x => new { Ok = int.TryParse(x.Id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id), Id = x.Id, Item = x })
            .Where(x => x.Ok)
            .ToDictionary(x => int.Parse(x.Id!, CultureInfo.InvariantCulture), x => x.Item);

        var totalIcbper = nota.ICBPER ?? 0m;
        var totalDocumento = nota.NotaTotal ?? (detalles.Sum(x => x.DetalleImporte ?? 0m) + totalIcbper);

        var request = new EnviarFacturaRequest
        {
            NOTA_ID = notaId,
            TIPO_OPERACION = "0101",
            HORA_REGISTRO = NormalizarHoraRegistro(ResolverHoraRegistroDesdeNota(nota.NotaFechaPago, nota.NotaFecha)),
            SUB_TOTAL = 0m,
            TOTAL = totalDocumento,
            TOTAL_IGV = 0m,
            TOTAL_ISC = 0m,
            TOTAL_ICBPER = totalIcbper,
            TOTAL_OTR_IMP = 0m,
            TOTAL_EXPORTACION = 0m,
            TOTAL_DESCUENTO = nota.NotaDescuento ?? 0m,
            TOTAL_GRATUITAS = 0m,
            TOTAL_GRAVADAS = 0m,
            TOTAL_EXONERADAS = 0m,
            TOTAL_INAFECTA = 0m,
            POR_IGV = PorcentajeIgvDefault,
            TOTAL_LETRAS = Letras.enletras(totalDocumento.ToString("N2", CultureInfo.InvariantCulture)) + " SOLES",
            NRO_COMPROBANTE = $"{(nota.NotaSerie ?? string.Empty).Trim()}-{numeroComprobante}".Trim('-'),
            FECHA_DOCUMENTO = FormatearFechaIso(nota.NotaFecha),
            FECHA_VTO = FormatearFechaIso(nota.NotaFechaPago ?? nota.NotaFecha),
            COD_TIPO_DOCUMENTO = "01",
            COD_MONEDA = "PEN",
            NRO_DOCUMENTO_CLIENTE = ObtenerDocumentoCliente(cliente),
            RAZON_SOCIAL_CLIENTE = cliente.ClienteRazon?.Trim(),
            TIPO_DOCUMENTO_CLIENTE = InferirTipoDocumentoCliente(null, ObtenerDocumentoCliente(cliente)),
            DIRECCION_CLIENTE = string.IsNullOrWhiteSpace(cliente.ClienteDireccion) ? "-" : cliente.ClienteDireccion.Trim(),
            CIUDAD_CLIENTE = ubigeoCliente?.Provincia ?? compania.CompaniaNomUBG?.Trim() ?? compania.CompaniaDistrito?.Trim(),
            COD_PAIS_CLIENTE = "PE",
            COD_UBIGEO_CLIENTE = compania.CompaniaCodigoUBG?.Trim(),
            DEPARTAMENTO_CLIENTE = ubigeoCliente?.Departamento ?? compania.CompaniaNomUBG?.Trim() ?? compania.CompaniaDistrito?.Trim(),
            PROVINCIA_CLIENTE = ubigeoCliente?.Provincia ?? compania.CompaniaNomUBG?.Trim() ?? compania.CompaniaDistrito?.Trim(),
            DISTRITO_CLIENTE = ubigeoCliente?.Distrito ?? compania.CompaniaDistrito?.Trim() ?? compania.CompaniaNomUBG?.Trim(),
            NRO_DOCUMENTO_EMPRESA = compania.CompaniaRUC?.Trim(),
            TIPO_DOCUMENTO_EMPRESA = "6",
            NOMBRE_COMERCIAL_EMPRESA = string.IsNullOrWhiteSpace(compania.CompaniaComercial) ? compania.CompaniaRazonSocial?.Trim() : compania.CompaniaComercial.Trim(),
            CODIGO_UBIGEO_EMPRESA = compania.CompaniaCodigoUBG?.Trim(),
            DIRECCION_EMPRESA = string.IsNullOrWhiteSpace(compania.CompaniaDirecSunat) ? compania.CompaniaDireccion?.Trim() : compania.CompaniaDirecSunat.Trim(),
            CONTACTO_EMPRESA = compania.CompaniaTelefono?.Trim() ?? string.Empty,
            DEPARTAMENTO_EMPRESA = ubigeoEmpresa?.Departamento ?? compania.CompaniaNomUBG?.Trim() ?? compania.CompaniaDistrito?.Trim(),
            PROVINCIA_EMPRESA = ubigeoEmpresa?.Provincia ?? compania.CompaniaNomUBG?.Trim() ?? compania.CompaniaDistrito?.Trim(),
            DISTRITO_EMPRESA = ubigeoEmpresa?.Distrito ?? compania.CompaniaDistrito?.Trim() ?? compania.CompaniaNomUBG?.Trim(),
            CODIGO_PAIS_EMPRESA = "PE",
            RAZON_SOCIAL_EMPRESA = compania.CompaniaRazonSocial?.Trim(),
            USUARIO_SOL_EMPRESA = credencialesCpe.UsuarioSOL?.Trim(),
            PASS_SOL_EMPRESA = credencialesCpe.ClaveSOL?.Trim(),
            CONTRA_FIRMA = credencialesCpe.ClaveCertificado?.Trim(),
            TIPO_PROCESO = JsonSerializer.SerializeToElement(tipoProceso),
            FORMA_PAGO = ResolverFormaPagoFactura(nota),
            GLOSA = nota.NotaConcepto?.Trim() ?? string.Empty,
            RUTA_PFX = credencialesCpe.CertificadoPFX?.Trim(),
            CODIGO_ANEXO = "0000"
        };

        var detalleFactura = new List<EnviarFacturaDetalleRequest>();
        var indice = 1;

        foreach (var detalle in detalles)
        {
            if (!detalle.IdProducto.HasValue || detalle.IdProducto.Value <= 0)
            {
                _logger.LogWarning("La FACTURA {NotaId} tiene un detalle sin IdProducto. Se omitira en la emision automatica.", notaId);
                indice++;
                continue;
            }

            var producto = await _productos.ObtenerPorIdAsync(detalle.IdProducto.Value, cancellationToken);
            var codigoSunat = string.Empty;
            if (producto?.IdSubLinea.HasValue == true &&
                lineasPorId.TryGetValue(Convert.ToInt32(producto.IdSubLinea.Value, CultureInfo.InvariantCulture), out var linea))
            {
                codigoSunat = linea.CodigoSunat?.Trim() ?? string.Empty;
            }

            if (string.IsNullOrWhiteSpace(codigoSunat))
            {
                codigoSunat = CodigoSunatFacturaFallback;
                _logger.LogWarning(
                    "El producto {ProductoId} no tiene CodigoSunat configurado. Se usará el fallback temporal {CodigoSunat} para la FACTURA {NotaId}.",
                    detalle.IdProducto.Value,
                    codigoSunat,
                    notaId);
            }

            var cantidad = detalle.DetalleCantidad ?? 0m;
            var importeBruto = detalle.DetalleImporte ?? 0m;
            var precioOriginal = detalle.DetallePrecio ?? (cantidad > 0 ? (importeBruto / cantidad) : 0m);

            detalleFactura.Add(new EnviarFacturaDetalleRequest
            {
                item = indice,
                unidadMedida = NormalizarUnidadMedidaSunat(detalle.DetalleUm, producto?.ProductoUM),
                cantidad = cantidad,
                precio = precioOriginal,
                importe = importeBruto,
                precioSinImpuesto = 0m,
                igv = 0m,
                codTipoOperacion = "10",
                codigo = string.IsNullOrWhiteSpace(producto?.ProductoCodigo)
                    ? $"PROD{detalle.IdProducto.Value}"
                    : producto.ProductoCodigo.Trim(),
                codigoSunat = codigoSunat,
                descripcion = string.IsNullOrWhiteSpace(detalle.DetalleDescripcion)
                    ? producto?.ProductoNombre?.Trim()
                    : detalle.DetalleDescripcion.Trim(),
                descuento = 0m,
                subTotal = 0m
            });

            indice++;
        }

        request.detalle = detalleFactura;
        AplicarCalculoTributarioParaEnvio(request);
        request.TOTAL_LETRAS = Letras.enletras((request.TOTAL ?? 0m).ToString("N2", CultureInfo.InvariantCulture)) + " SOLES";
        return request;
    }

    private async Task<object> IntentarEmitirBoletaDesdeOrdenAsync(
        NotaPedido nota,
        IReadOnlyList<DetalleNota> detalles,
        string? resultadoRegistro,
        CancellationToken cancellationToken)
    {
        if (!EsBoleta(nota.NotaDocu))
        {
            return CrearRespuestaFacturaPendiente("La orden registrada no corresponde a una BOLETA.");
        }

        try
        {
            var notaId = ExtraerNotaIdDeRegistro(resultadoRegistro) ?? (nota.NotaId > 0 ? nota.NotaId : null);
            var numeroComprobante = ResolverNumeroComprobanteDesdeRegistro(resultadoRegistro, nota.NotaNumero);
            if (!notaId.HasValue || notaId.Value <= 0)
            {
                _logger.LogWarning("No se pudo determinar NotaId para emitir la boleta automaticamente. Resultado registro: {Resultado}", resultadoRegistro);
                return CrearRespuestaFacturaPendiente("La orden se registró, pero no se pudo determinar el NotaId para emitir la boleta.");
            }

            if (nota.CompaniaId.HasValue && nota.CompaniaId.Value > 0)
            {
                var companias = await _companias.ListarAsync(page: 1, pageSize: 1000, cancellationToken: cancellationToken);
                var compania = companias.FirstOrDefault(x => x.CompaniaId == nota.CompaniaId.Value);
                if (compania?.BoletaPorLote == true)
                {
                    return CrearRespuestaFacturaPendiente("La boleta se registró y quedó pendiente para resumen/lote.");
                }
            }

            var requestBoleta = await ConstruirRequestBoletaDesdeOrdenAsync(nota, detalles, notaId.Value, numeroComprobante, cancellationToken);
            if (requestBoleta is null)
            {
                return CrearRespuestaFacturaPendiente("La orden se registró, pero no se pudo completar la informacion necesaria para emitir la boleta.");
            }

            requestBoleta = NormalizarRequestBoleta(requestBoleta);
            var errores = ValidarRequestBoleta(requestBoleta);
            if (errores.Count > 0)
            {
                _logger.LogWarning(
                    "La orden BOLETA {NotaId} se registro pero no se emitio automaticamente por datos faltantes: {Errores}",
                    notaId.Value,
                    string.Join(" | ", errores));
                return CrearRespuestaFacturaPendiente("La orden se registró, pero faltan datos para emitir la boleta: " + string.Join(" | ", errores));
            }

            var tipoProceso = ParseTipoProceso(requestBoleta.TIPO_PROCESO);
            if (!tipoProceso.HasValue || tipoProceso.Value < 1 || tipoProceso.Value > 3)
            {
                _logger.LogWarning("La orden BOLETA {NotaId} se registro pero no se emitio automaticamente por TIPO_PROCESO invalido.", notaId.Value);
                return CrearRespuestaFacturaPendiente("La orden se registró, pero el TIPO_PROCESO configurado es inválido para emitir la boleta.");
            }

            var respuesta = await EjecutarEnvioBoletaAsync(requestBoleta, tipoProceso.Value, cancellationToken);
            var respuestaJson = JsonSerializer.Serialize(respuesta);
            _logger.LogInformation("Resultado de emision automatica de BOLETA para NotaId {NotaId}: {Respuesta}", notaId.Value, respuestaJson);
            return respuesta;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "La orden BOLETA se registro, pero la emision automatica fallo y quedo pendiente para reintento.");
            return CrearRespuestaFacturaPendiente("La orden se registró, pero la emisión automática al OCE/SUNAT falló: " + ex.Message);
        }
    }

    private async Task<EnviarFacturaRequest?> ConstruirRequestBoletaDesdeOrdenAsync(
        NotaPedido nota,
        IReadOnlyList<DetalleNota> detalles,
        long notaId,
        string numeroComprobante,
        CancellationToken cancellationToken)
    {
        var request = await ConstruirRequestFacturaDesdeOrdenAsync(nota, detalles, notaId, numeroComprobante, cancellationToken);
        if (request is null)
        {
            return null;
        }

        request.COD_TIPO_DOCUMENTO = "03";
        request.detalle ??= new List<EnviarFacturaDetalleRequest>();
        foreach (var item in request.detalle)
        {
            if (string.IsNullOrWhiteSpace(item.codigoSunat))
            {
                item.codigoSunat = CodigoSunatBoletaFallback;
            }
        }

        if (string.IsNullOrWhiteSpace(request.NRO_DOCUMENTO_CLIENTE))
        {
            request.NRO_DOCUMENTO_CLIENTE = "00000000";
        }

        request.TIPO_DOCUMENTO_CLIENTE = InferirTipoDocumentoCliente(request.TIPO_DOCUMENTO_CLIENTE, request.NRO_DOCUMENTO_CLIENTE);
        if (string.IsNullOrWhiteSpace(request.TIPO_DOCUMENTO_CLIENTE))
        {
            request.TIPO_DOCUMENTO_CLIENTE = "1";
        }

        if (string.IsNullOrWhiteSpace(request.RAZON_SOCIAL_CLIENTE))
        {
            request.RAZON_SOCIAL_CLIENTE = "VARIOS";
        }

        return request;
    }

    private async Task<(EnviarFacturaRequest? Request, int StatusCode, string Mensaje)> ConstruirRequestAnulacionDocumentoIndividualAsync(
        AnularBoletaIndividualRequest payload,
        string tipoDocumento,
        CancellationToken cancellationToken,
        bool registrarAceptada = false)
    {
        var requestBusqueda = new EnviarFacturaRequest
        {
            DOCU_ID = payload.DOCU_ID,
            NRO_DOCUMENTO_MODIFICA = payload.NRO_DOCUMENTO_MODIFICA
        };

        var origen = await ObtenerOrigenNotaCreditoDesdeBdAsync(requestBusqueda, cancellationToken);
        if (origen is null)
        {
            return (null, (int)HttpStatusCode.NotFound, "No se encontró el documento a anular (DOCU_ID/NRO_DOCUMENTO_MODIFICA).");
        }

        if (!string.Equals(origen.TipoCodigo, tipoDocumento, StringComparison.Ordinal))
        {
            return (null, (int)HttpStatusCode.BadRequest, $"El documento encontrado no corresponde al tipo {tipoDocumento}.");
        }

        if (string.Equals(origen.Estado, "ANULADO", StringComparison.OrdinalIgnoreCase))
        {
            return (null, (int)HttpStatusCode.Conflict, "El documento ya se encuentra ANULADO.");
        }

        if (EsPagoVariosPagado(origen))
        {
            return (null, (int)HttpStatusCode.Conflict, "No se puede anular una venta PAGO/VARIOS que ya fue pagada.");
        }

        var bloqueo = await ObtenerBloqueoAnulacionConfiguradaAsync(origen, cancellationToken);
        if (bloqueo is not null)
        {
            return (null, (int)HttpStatusCode.Conflict, bloqueo);
        }

        if (origen.CompaniaId <= 0)
        {
            return (null, (int)HttpStatusCode.BadRequest, "La boleta no tiene CompaniaId válido.");
        }

        var companias = await _companias.ListarAsync(page: 1, pageSize: 1000, cancellationToken: cancellationToken);
        var compania = companias.FirstOrDefault(x => x.CompaniaId == origen.CompaniaId);
        if (compania is null)
        {
            return (null, (int)HttpStatusCode.NotFound, $"No se encontró la compañía {origen.CompaniaId} para construir la nota de crédito.");
        }

        var credenciales = AplicarFallbackCredencialesSunat(
            await _mediator.ObtenerCredencialesSunatAsync(origen.CompaniaId, cancellationToken));
        if (!TieneCredencialesSunatMinimas(credenciales))
        {
            return (null, (int)HttpStatusCode.BadRequest, "La compañía no tiene credenciales SUNAT/OSE completas.");
        }
        var credencialesCpe = credenciales!;

        var esFactura = tipoDocumento == "01";
        var seriePreferidaNc = registrarAceptada
            ? SepararSerieNumeroComprobante(payload.NRO_COMPROBANTE).Item1
            : await ObtenerSerieNotaCreditoMaquinaAsync(payload.MachineName, cancellationToken);
        if (string.IsNullOrWhiteSpace(seriePreferidaNc))
            return (null, (int)HttpStatusCode.BadRequest, "La computadora no tiene una serie de nota de crédito válida en MAQUINAS.");
        var (serieNc, numeroNc) = registrarAceptada
            ? SepararSerieNumeroComprobante(payload.NRO_COMPROBANTE)
            : await ObtenerSerieNumeroNotaCreditoAsync(origen.CompaniaId, seriePreferidaNc, cancellationToken);
        if (string.IsNullOrWhiteSpace(serieNc) || string.IsNullOrWhiteSpace(numeroNc))
        {
            return (null, (int)HttpStatusCode.BadRequest, "No se pudo generar el correlativo de nota de crédito. Verifique SerieNC en MAQUINAS.");
        }

        var fechaDocumento = ObtenerAhoraCpe().Date;

        if (origen.Detalles.Count == 0)
        {
            return (null, (int)HttpStatusCode.BadRequest, "La boleta no tiene detalle para construir la nota de crédito.");
        }

        var ubigeoEmpresa = await ObtenerUbigeoAsync(compania.CompaniaCodigoUBG, cancellationToken);
        var ubigeoCliente = ubigeoEmpresa;
        var tipoProceso = ResolverTipoProcesoDesdeCredenciales(credencialesCpe);

        var nroDocumentoCliente = !string.IsNullOrWhiteSpace(origen.ClienteRuc)
            ? origen.ClienteRuc.Trim()
            : !string.IsNullOrWhiteSpace(origen.ClienteDni)
                ? origen.ClienteDni.Trim()
                : "00000000";

        var tipoDocumentoCliente = InferirTipoDocumentoCliente(null, nroDocumentoCliente);
        if (string.IsNullOrWhiteSpace(tipoDocumentoCliente))
        {
            tipoDocumentoCliente = "1";
        }

        var codTipoMotivo = "01";
        var descripcionMotivo = string.IsNullOrWhiteSpace(payload.DESCRIPCION_MOTIVO)
            ? DocuConceptoNotaCreditoDefault
            : payload.DESCRIPCION_MOTIVO.Trim();
        var referenciaDocumento = $"{origen.Serie}-{origen.Numero}".Trim('-');
        var ticketManual = (payload.TICKET_REFERENCIA ?? string.Empty).Trim();
        var ticketResumenBoleta = !esFactura && !string.IsNullOrWhiteSpace(ticketManual)
            ? ticketManual
            : !esFactura
                ? await ObtenerTicketResumenBoletaAsync(origen, cancellationToken)
                : string.Empty;
        var tipoComprobanteModifica = esFactura
            ? "01"
            : string.IsNullOrWhiteSpace(ticketResumenBoleta) ? "03" : "12";
        var referenciaModifica = string.IsNullOrWhiteSpace(ticketResumenBoleta)
            ? referenciaDocumento
            : ticketResumenBoleta;

        var detalleNc = new List<EnviarFacturaDetalleRequest>();
        var item = 1;
        foreach (var detalle in origen.Detalles)
        {
            var cantidad = detalle.Cantidad > 0m ? detalle.Cantidad : 1m;
            var importe = detalle.Importe;
            if (importe <= 0m && detalle.Precio > 0m)
            {
                importe = detalle.Precio * cantidad;
            }

            var precio = detalle.Precio > 0m
                ? detalle.Precio
                : (cantidad > 0m ? importe / cantidad : 0m);

            detalleNc.Add(new EnviarFacturaDetalleRequest
            {
                item = item,
                unidadMedida = NormalizarUnidadMedidaSunat(detalle.Um, detalle.Um),
                cantidad = cantidad,
                precio = precio,
                importe = importe,
                precioSinImpuesto = 0m,
                igv = 0m,
                codTipoOperacion = "10",
                codigo = $"PROD{detalle.IdProducto}",
                codigoSunat = string.IsNullOrWhiteSpace(detalle.CodigoSunat)
                    ? CodigoSunatNotaCreditoFallback
                    : detalle.CodigoSunat.Trim(),
                descripcion = string.IsNullOrWhiteSpace(detalle.Descripcion)
                    ? $"ITEM {item}"
                    : detalle.Descripcion.Trim(),
                descuento = 0m,
                subTotal = 0m
            });
            item++;
        }

        var requestNc = new EnviarFacturaRequest
        {
            NOTA_ID = origen.NotaId,
            DOCU_ID = origen.DocuId,
            TIPO_OPERACION = "0101",
            HORA_REGISTRO = ObtenerAhoraCpe().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            SUB_TOTAL = origen.SubTotal,
            TOTAL = origen.Total,
            TOTAL_IGV = origen.Igv,
            TOTAL_ISC = 0m,
            TOTAL_ICBPER = origen.Icbper,
            TOTAL_OTR_IMP = 0m,
            TOTAL_EXPORTACION = 0m,
            TOTAL_DESCUENTO = origen.Descuento,
            TOTAL_GRATUITAS = 0m,
            TOTAL_GRAVADAS = origen.Gravada,
            TOTAL_EXONERADAS = 0m,
            TOTAL_INAFECTA = 0m,
            POR_IGV = PorcentajeIgvDefault,
            TOTAL_LETRAS = Letras.enletras((origen.Total).ToString("N2", CultureInfo.InvariantCulture)) + " SOLES",
            NRO_COMPROBANTE = $"{serieNc}-{numeroNc}".Trim('-'),
            FECHA_DOCUMENTO = fechaDocumento.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            FECHA_VTO = fechaDocumento.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            COD_TIPO_DOCUMENTO = "07",
            COD_MONEDA = "PEN",
            NRO_DOCUMENTO_CLIENTE = nroDocumentoCliente,
            RAZON_SOCIAL_CLIENTE = string.IsNullOrWhiteSpace(origen.ClienteRazon) ? "VARIOS" : origen.ClienteRazon.Trim(),
            TIPO_DOCUMENTO_CLIENTE = tipoDocumentoCliente,
            DIRECCION_CLIENTE = string.IsNullOrWhiteSpace(origen.DireccionFiscal) ? "-" : origen.DireccionFiscal.Trim(),
            CIUDAD_CLIENTE = ubigeoCliente?.Provincia ?? compania.CompaniaNomUBG?.Trim() ?? compania.CompaniaDistrito?.Trim(),
            COD_PAIS_CLIENTE = "PE",
            COD_UBIGEO_CLIENTE = compania.CompaniaCodigoUBG?.Trim(),
            DEPARTAMENTO_CLIENTE = ubigeoCliente?.Departamento ?? compania.CompaniaNomUBG?.Trim() ?? compania.CompaniaDistrito?.Trim(),
            PROVINCIA_CLIENTE = ubigeoCliente?.Provincia ?? compania.CompaniaNomUBG?.Trim() ?? compania.CompaniaDistrito?.Trim(),
            DISTRITO_CLIENTE = ubigeoCliente?.Distrito ?? compania.CompaniaDistrito?.Trim() ?? compania.CompaniaNomUBG?.Trim(),
            NRO_DOCUMENTO_EMPRESA = compania.CompaniaRUC?.Trim(),
            TIPO_DOCUMENTO_EMPRESA = "6",
            NOMBRE_COMERCIAL_EMPRESA = string.IsNullOrWhiteSpace(compania.CompaniaComercial)
                ? compania.CompaniaRazonSocial?.Trim()
                : compania.CompaniaComercial.Trim(),
            CODIGO_UBIGEO_EMPRESA = compania.CompaniaCodigoUBG?.Trim(),
            DIRECCION_EMPRESA = string.IsNullOrWhiteSpace(compania.CompaniaDirecSunat)
                ? compania.CompaniaDireccion?.Trim()
                : compania.CompaniaDirecSunat.Trim(),
            CONTACTO_EMPRESA = compania.CompaniaTelefono?.Trim() ?? string.Empty,
            DEPARTAMENTO_EMPRESA = ubigeoEmpresa?.Departamento ?? compania.CompaniaNomUBG?.Trim() ?? compania.CompaniaDistrito?.Trim(),
            PROVINCIA_EMPRESA = ubigeoEmpresa?.Provincia ?? compania.CompaniaNomUBG?.Trim() ?? compania.CompaniaDistrito?.Trim(),
            DISTRITO_EMPRESA = ubigeoEmpresa?.Distrito ?? compania.CompaniaDistrito?.Trim() ?? compania.CompaniaNomUBG?.Trim(),
            CODIGO_PAIS_EMPRESA = "PE",
            RAZON_SOCIAL_EMPRESA = compania.CompaniaRazonSocial?.Trim(),
            USUARIO_SOL_EMPRESA = credencialesCpe.UsuarioSOL?.Trim(),
            PASS_SOL_EMPRESA = credencialesCpe.ClaveSOL?.Trim(),
            CONTRA_FIRMA = credencialesCpe.ClaveCertificado?.Trim(),
            TIPO_PROCESO = JsonSerializer.SerializeToElement(tipoProceso),
            FORMA_PAGO = string.IsNullOrWhiteSpace(origen.FormaPago) ? "Contado" : origen.FormaPago.Trim(),
            GLOSA = descripcionMotivo,
            RUTA_PFX = credencialesCpe.CertificadoPFX?.Trim(),
            CODIGO_ANEXO = "0000",
            TIPO_COMPROBANTE_MODIFICA = tipoComprobanteModifica,
            NRO_DOCUMENTO_MODIFICA = referenciaModifica,
            COD_TIPO_MOTIVO = codTipoMotivo,
            DESCRIPCION_MOTIVO = descripcionMotivo,
            detalle = detalleNc
        };

        AplicarCalculoTributarioParaEnvio(requestNc);
        requestNc.TOTAL_LETRAS = Letras.enletras((requestNc.TOTAL ?? 0m).ToString("N2", CultureInfo.InvariantCulture)) + " SOLES";

        return (requestNc, (int)HttpStatusCode.OK, "OK");
    }

    private async Task<(string Serie, string Numero)> ObtenerSerieNumeroNotaCreditoAsync(
        int companiaId,
        string seriePreferida,
        CancellationToken cancellationToken)
    {
        if (companiaId <= 0)
        {
            return (string.Empty, string.Empty);
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return (string.Empty, string.Empty);
        }

        const string sql = """
            DECLARE @SerieNC NVARCHAR(10) = @SeriePreferida;

            DECLARE @NumeroNC NVARCHAR(20);
            BEGIN TRY
                SELECT @NumeroNC = NULLIF(
                    LTRIM(RTRIM(dbo.genenerarNroFactura(@SerieNC, @CompaniaId, 'NOTA DE CREDITO'))),
                    ''
                );
            END TRY
            BEGIN CATCH
                SET @NumeroNC = NULL;
            END CATCH;

            IF @NumeroNC IS NULL
            BEGIN
                SELECT @NumeroNC = RIGHT(
                    '00000000' + CONVERT(
                        VARCHAR(20),
                        ISNULL(MAX(CONVERT(INT, CASE
                            WHEN LEN(RTRIM(ISNULL(d.DocuNumero, ''))) >= 8
                             AND RIGHT(ISNULL(d.DocuNumero, ''), 8) NOT LIKE '%[^0-9]%'
                            THEN RIGHT(d.DocuNumero, 8)
                            ELSE '0'
                        END)), 0) + 1
                    ),
                    8
                )
                FROM DocumentoVenta d
                WHERE d.CompaniaId = @CompaniaId
                  AND d.DocuDocumento = 'NOTA DE CREDITO'
                  AND d.DocuSerie = @SerieNC;
            END;

            SELECT
                @SerieNC AS SerieNC,
                @NumeroNC AS NumeroNC;
            """;

        await using var con = new SqlConnection(connectionString);
        await using var cmd = new SqlCommand(sql, con);
        cmd.Parameters.AddWithValue("@CompaniaId", companiaId);
        cmd.Parameters.AddWithValue("@SeriePreferida", (object?)seriePreferida ?? DBNull.Value);

        await con.OpenAsync(cancellationToken);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return (string.Empty, string.Empty);
        }

        var serie = reader["SerieNC"]?.ToString()?.Trim() ?? string.Empty;
        var numero = reader["NumeroNC"]?.ToString()?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(numero))
        {
            numero = "00000001";
        }
        return (serie, numero);
    }

    private static string ResolverSerieNcParaBoleta(string? serieBoleta)
    {
        var serieLimpia = (serieBoleta ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(serieLimpia))
        {
            return "BN01";
        }

        if (serieLimpia.Length >= 4 && serieLimpia.StartsWith("BA", StringComparison.Ordinal))
        {
            return $"BN{serieLimpia.Substring(2)}";
        }

        if (serieLimpia.StartsWith("B", StringComparison.Ordinal) && serieLimpia.Length >= 2)
        {
            return $"BN{serieLimpia.Substring(1)}";
        }

        if (serieLimpia.StartsWith("BN", StringComparison.Ordinal))
        {
            return serieLimpia;
        }

        return "BN01";
    }

    private async Task<(string Serie, string UltimoNumero, string Numero)> ObtenerSerieNumeroFacturaServicioAsync(
        int companiaId,
        string? seriePreferida,
        CancellationToken cancellationToken)
    {
        if (companiaId <= 0)
        {
            return (string.Empty, string.Empty, string.Empty);
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return (string.Empty, string.Empty, string.Empty);
        }

        const string sql = """
            DECLARE @SerieFactura NVARCHAR(10) = NULLIF(UPPER(LTRIM(RTRIM(@SeriePreferida))), '');

            IF @SerieFactura IS NULL
            BEGIN
                SELECT TOP (1)
                    @SerieFactura = NULLIF(UPPER(LTRIM(RTRIM(SerieFactura))), '')
                FROM MAQUINAS
                WHERE NULLIF(LTRIM(RTRIM(SerieFactura)), '') IS NOT NULL
                ORDER BY IdMaquina DESC;
            END;

            IF @SerieFactura IS NULL
            BEGIN
                SELECT TOP (1)
                    @SerieFactura = NULLIF(UPPER(LTRIM(RTRIM(d.DocuSerie))), '')
                FROM DocumentoVenta d
                WHERE d.CompaniaId = @CompaniaId
                  AND d.DocuDocumento = 'FACTURA'
                  AND NULLIF(LTRIM(RTRIM(d.DocuSerie)), '') IS NOT NULL
                ORDER BY d.DocuId DESC;
            END;

            IF @SerieFactura IS NULL
            BEGIN
                SET @SerieFactura = 'F001';
            END;

            DECLARE @UltimoNumero NVARCHAR(20);
            SELECT @UltimoNumero = RIGHT(
                '00000000' + CONVERT(
                    VARCHAR(20),
                    ISNULL(MAX(CONVERT(INT, CASE
                        WHEN LEN(RTRIM(ISNULL(d.DocuNumero, ''))) >= 8
                         AND RIGHT(ISNULL(d.DocuNumero, ''), 8) NOT LIKE '%[^0-9]%'
                        THEN RIGHT(d.DocuNumero, 8)
                        ELSE '0'
                    END)), 0)
                ),
                8
            )
            FROM DocumentoVenta d
            WHERE d.CompaniaId = @CompaniaId
              AND d.DocuDocumento = 'FACTURA'
              AND d.DocuSerie = @SerieFactura;

            DECLARE @NumeroFactura NVARCHAR(20);
            BEGIN TRY
                SELECT @NumeroFactura = NULLIF(
                    LTRIM(RTRIM(dbo.genenerarNroFactura(@SerieFactura, @CompaniaId, 'FACTURA'))),
                    ''
                );
            END TRY
            BEGIN CATCH
                SET @NumeroFactura = NULL;
            END CATCH;

            IF @NumeroFactura IS NULL
            BEGIN
                SELECT @NumeroFactura = RIGHT(
                    '00000000' + CONVERT(
                        VARCHAR(20),
                        ISNULL(MAX(CONVERT(INT, CASE
                            WHEN LEN(RTRIM(ISNULL(d.DocuNumero, ''))) >= 8
                             AND RIGHT(ISNULL(d.DocuNumero, ''), 8) NOT LIKE '%[^0-9]%'
                            THEN RIGHT(d.DocuNumero, 8)
                            ELSE '0'
                        END)), 0) + 1
                    ),
                    8
                )
                FROM DocumentoVenta d
                WHERE d.CompaniaId = @CompaniaId
                  AND d.DocuDocumento = 'FACTURA'
                  AND d.DocuSerie = @SerieFactura;
            END;

            SELECT
                @SerieFactura AS SerieFactura,
                NULLIF(@UltimoNumero, '00000000') AS UltimoNumero,
                @NumeroFactura AS NumeroFactura;
            """;

        await using var con = new SqlConnection(connectionString);
        await using var cmd = new SqlCommand(sql, con);
        cmd.Parameters.AddWithValue("@CompaniaId", companiaId);
        cmd.Parameters.AddWithValue("@SeriePreferida", (object?)seriePreferida ?? DBNull.Value);

        await con.OpenAsync(cancellationToken);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return (string.Empty, string.Empty, string.Empty);
        }

        var serie = reader["SerieFactura"]?.ToString()?.Trim() ?? string.Empty;
        var ultimoNumero = reader["UltimoNumero"]?.ToString()?.Trim() ?? string.Empty;
        var numero = reader["NumeroFactura"]?.ToString()?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(numero))
        {
            numero = "00000001";
        }

        return (serie, ultimoNumero, numero);
    }

    private async Task<string> ObtenerTicketResumenBoletaAsync(
        NotaCreditoOrigenBd origen,
        CancellationToken cancellationToken)
    {
        if (origen.CompaniaId <= 0 ||
            string.IsNullOrWhiteSpace(origen.Serie) ||
            string.IsNullOrWhiteSpace(origen.Numero))
        {
            return string.Empty;
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return string.Empty;
        }

        var comprobante = $"{origen.Serie}-{origen.Numero}";

        const string sql = """
            SELECT TOP (1)
                ISNULL(LTRIM(RTRIM(ResumenTiket)), '') AS Ticket,
                ISNULL(LTRIM(RTRIM(RangoNumero)), '') AS RangoNumero,
                FechaReferencia,
                ResumenId
            FROM ResumenBoletas
            WHERE CompaniaId = @CompaniaId
              AND ISNULL(LTRIM(RTRIM(ResumenTiket)), '') <> ''
              AND (
                    UPPER(ISNULL(RangoNumero, '')) LIKE '%' + UPPER(@Comprobante) + '%'
                 OR UPPER(ISNULL(RangoNumero, '')) LIKE '%' + UPPER(@NumeroSolo) + '%'
                  )
            ORDER BY ResumenId DESC;
            """;

        await using var con = new SqlConnection(connectionString);
        await using var cmd = new SqlCommand(sql, con);
        cmd.Parameters.AddWithValue("@CompaniaId", origen.CompaniaId);
        cmd.Parameters.AddWithValue("@Comprobante", comprobante);
        cmd.Parameters.AddWithValue("@NumeroSolo", origen.Numero);

        await con.OpenAsync(cancellationToken);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            var ticket = reader["Ticket"]?.ToString()?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(ticket))
            {
                return ticket;
            }
        }

        const string sqlFallback = """
            SELECT TOP (200)
                ISNULL(LTRIM(RTRIM(ResumenTiket)), '') AS Ticket,
                ISNULL(LTRIM(RTRIM(RangoNumero)), '') AS RangoNumero,
                ResumenId
            FROM ResumenBoletas
            WHERE CompaniaId = @CompaniaId
              AND ISNULL(LTRIM(RTRIM(ResumenTiket)), '') <> ''
            ORDER BY ResumenId DESC;
            """;

        await using var cmdFallback = new SqlCommand(sqlFallback, con);
        cmdFallback.Parameters.AddWithValue("@CompaniaId", origen.CompaniaId);
        await using var readerFallback = await cmdFallback.ExecuteReaderAsync(cancellationToken);
        while (await readerFallback.ReadAsync(cancellationToken))
        {
            var ticket = readerFallback["Ticket"]?.ToString()?.Trim() ?? string.Empty;
            var rangoNumero = readerFallback["RangoNumero"]?.ToString()?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(ticket) &&
                RangoResumenContieneBoleta(rangoNumero, origen.Serie, origen.Numero))
            {
                return ticket;
            }
        }

        return string.Empty;
    }

    private async Task<object> RegistrarResumenEnBaseDatosAsync(
        EnviarResumenBoletasRequest request,
        Dictionary<string, string>? respuestaLegacy,
        CancellationToken cancellationToken)
    {
        if (!request.COMPANIA_ID.HasValue || request.COMPANIA_ID.Value <= 0)
        {
            return new
            {
                ok = false,
                mensaje = "COMPANIA_ID es requerido para registrar el resumen en BD."
            };
        }

        if (!DateTime.TryParseExact(
                request.FECHA_REFERENCIA?.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var fechaReferencia))
        {
            return new
            {
                ok = false,
                mensaje = "FECHA_REFERENCIA es inválida para registrar el resumen en BD."
            };
        }

        if (!int.TryParse(request.SECUENCIA?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var secuencia) &&
            !int.TryParse(request.SECUENCIA?.Trim(), out secuencia))
        {
            return new
            {
                ok = false,
                mensaje = "SECUENCIA es inválida para registrar el resumen en BD."
            };
        }

        var docuIds = (request.detalle ?? new List<EnviarResumenBoletasDetalleRequest>())
            .Where(x => x is not null && x.docuId.HasValue && x.docuId.Value > 0)
            .Select(x => x.docuId!.Value)
            .Distinct()
            .ToList();

        if (docuIds.Count == 0)
        {
            return new
            {
                ok = false,
                mensaje = "No se pudo registrar en BD: se requiere detalle.docuId para actualizar DocumentoVenta."
            };
        }

        var total = request.TOTAL ?? (request.detalle?.Sum(x => x?.total ?? 0m) ?? 0m);
        var igv = request.IGV ?? (request.detalle?.Sum(x => x?.igv ?? 0m) ?? 0m);
        var icbper = request.ICBPER ?? (request.detalle?.Sum(x => x?.icbper ?? 0m) ?? 0m);
        var subTotal = request.SUBTOTAL ?? (total - igv - icbper);
        if (subTotal < 0m) subTotal = 0m;

        var ticket = ResolverTicketRespuestaLegacy(respuestaLegacy);
        var codigoSunat = ObtenerValorLegacy(respuestaLegacy, "cod_sunat");
        var hashCdr = ObtenerValorLegacy(respuestaLegacy, "hash_cdr");
        var usuarioDocumento = await _mediator.ObtenerUsuarioDocumentoVentaAsync(
            docuIds.Select(x => (long)x),
            cancellationToken);
        var usuario = ResolverUsuarioRegistroResumen(request, usuarioDocumento, User);
        var estado = ResolverEstadoResumen(request);
        var rangoNumeros = ResolverRangoNumeros(request);
        var serie = string.IsNullOrWhiteSpace(request.SERIE) ? "RC" : request.SERIE.Trim();

        var cabecera = string.Join("|", new[]
        {
            request.COMPANIA_ID.Value.ToString(CultureInfo.InvariantCulture),
            SanitizarCampoListaOrden(serie),
            secuencia.ToString(CultureInfo.InvariantCulture),
            fechaReferencia.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            FormatearDecimalListaOrden(subTotal),
            FormatearDecimalListaOrden(igv),
            FormatearDecimalListaOrden(total),
            SanitizarCampoListaOrden(ticket),
            SanitizarCampoListaOrden(codigoSunat),
            SanitizarCampoListaOrden(hashCdr),
            SanitizarCampoListaOrden(usuario),
            estado.ToString(CultureInfo.InvariantCulture),
            SanitizarCampoListaOrden(rangoNumeros),
            FormatearDecimalListaOrden(icbper)
        });

        var detalle = string.Join(";", docuIds.Select(x => x.ToString(CultureInfo.InvariantCulture)));
        var listaOrden = $"{cabecera}[{detalle}";

        try
        {
            var resultado = await _mediator.RegistrarResumenBoletasAsync(listaOrden, cancellationToken);
            if (string.IsNullOrWhiteSpace(resultado))
            {
                return new
                {
                    ok = true,
                    mensaje = "SUNAT respondió OK y se ejecutó uspinsertarRBweb, pero el SP no devolvió payload."
                };
            }

            if (resultado == "~")
            {
                return new
                {
                    ok = true,
                    mensaje = "SUNAT respondió OK y se ejecutó uspinsertarRBweb. El SP devolvió '~' en el SELECT final.",
                    resultado
                };
            }

            return new
            {
                ok = true,
                resultado
            };
        }
        catch (Exception ex)
        {
            return new
            {
                ok = false,
                mensaje = $"SUNAT respondió OK, pero falló el registro en BD: {ex.Message}"
            };
        }
    }

    private static object NormalizarRespuestaResumen(
        Dictionary<string, string>? respuestaLegacy,
        string? mensajeError = null,
        object? registroBd = null)
    {
        var flgRta = ObtenerValorLegacy(respuestaLegacy, "flg_rta", "0");
        var mensaje = !string.IsNullOrWhiteSpace(mensajeError)
            ? mensajeError
            : ObtenerValorLegacy(respuestaLegacy, "mensaje");
        var codSunat = ObtenerValorLegacy(respuestaLegacy, "cod_sunat");
        var msjSunat = ObtenerValorLegacy(respuestaLegacy, "msj_sunat");
        var hashCpe = ObtenerValorLegacy(respuestaLegacy, "hash_cpe");
        var hashCdr = ObtenerValorLegacy(respuestaLegacy, "hash_cdr");
        var ticket = string.Equals(flgRta, "1", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(codSunat)
            ? msjSunat
            : string.Empty;

        return new
        {
            ok = string.Equals(flgRta, "1", StringComparison.Ordinal),
            flg_rta = flgRta,
            mensaje,
            cod_sunat = codSunat,
            msj_sunat = msjSunat,
            hash_cpe = hashCpe,
            hash_cdr = hashCdr,
            aceptado = string.Equals(flgRta, "1", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(codSunat),
            ticket,
            registro_bd = registroBd
        };
    }

    private async Task AdjuntarUrlsArchivosCpeAsync(
        EnviarFacturaRequest request,
        Dictionary<string, string>? respuestaLegacy,
        int tipoProceso,
        CancellationToken cancellationToken)
    {
        var nombreArchivo = ObtenerNombreArchivoCpe(request);
        if (string.IsNullOrWhiteSpace(nombreArchivo))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(request.XmlUrl) && string.IsNullOrWhiteSpace(request.DOCU_XML_URL))
        {
            var rutaXml = BuscarArchivoCpe(tipoProceso, $"{nombreArchivo}.XML");
            if (!string.IsNullOrWhiteSpace(rutaXml))
            {
                request.XmlUrl = await SubirArchivoCpeAsync(rutaXml, nombreArchivo, cancellationToken);
            }
        }

        if (string.IsNullOrWhiteSpace(request.CdrUrl) && string.IsNullOrWhiteSpace(request.DOCU_CDR_URL))
        {
            Exception? errorSubidaCdr = null;
            var rutaCdrXml = BuscarArchivoCpe(tipoProceso, $"R-{nombreArchivo}.xml")
                ?? BuscarArchivoCpe(tipoProceso, $"R-{nombreArchivo}.XML")
                ?? BuscarArchivoCpeEnTodosLosProcesos($"R-{nombreArchivo}.xml")
                ?? BuscarArchivoCpeEnTodosLosProcesos($"R-{nombreArchivo}.XML");
            if (!string.IsNullOrWhiteSpace(rutaCdrXml))
            {
                request.CdrUrl = await SubirArchivoCpeAsync(rutaCdrXml, nombreArchivo, cancellationToken);
            }

            var cdrBase64 = LimpiarBase64(ObtenerValorLegacy(respuestaLegacy, "cdr_base64"));
            if (string.IsNullOrWhiteSpace(request.CdrUrl) && TryDecodeBase64(cdrBase64, out var cdrBytes))
            {
                try
                {
                    request.CdrUrl = TryExtraerXmlDeZip(cdrBytes, out var cdrXmlBytes, out var cdrXmlNombre)
                        ? await SubirBytesCpeAsync(cdrXmlBytes, cdrXmlNombre, nombreArchivo, cancellationToken)
                        : await SubirBytesCpeAsync(cdrBytes, $"R-{nombreArchivo}.ZIP", nombreArchivo, cancellationToken);
                }
                catch (Exception ex)
                {
                    errorSubidaCdr = ex;
                }
            }

            if (string.IsNullOrWhiteSpace(request.CdrUrl))
            {
                var rutaCdrZip = BuscarArchivoCpe(tipoProceso, $"R-{nombreArchivo}.ZIP");
                if (!string.IsNullOrWhiteSpace(rutaCdrZip))
                {
                    try
                    {
                        request.CdrUrl = await SubirCdrZipComoXmlAsync(rutaCdrZip, nombreArchivo, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        errorSubidaCdr = ex;
                    }
                }

                if (string.IsNullOrWhiteSpace(request.CdrUrl))
                {
                    if (!string.IsNullOrWhiteSpace(rutaCdrXml))
                    {
                        request.CdrUrl = await SubirArchivoCpeAsync(rutaCdrXml, nombreArchivo, cancellationToken);
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(request.CdrUrl) && errorSubidaCdr is not null)
            {
                throw errorSubidaCdr;
            }
        }

        // PDF no viene del OSE. Por ahora queda vacío; solo guardamos XML y CDR.
    }

    private async Task<string> SubirArchivoCpeAsync(string rutaArchivo, string nombreArchivo, CancellationToken cancellationToken)
    {
        await using var stream = System.IO.File.OpenRead(rutaArchivo);
        return await SubirStreamCpeAsync(stream, Path.GetFileName(rutaArchivo), nombreArchivo, cancellationToken);
    }

    private async Task<string> SubirBytesCpeAsync(byte[] bytes, string nombreArchivoFisico, string nombreArchivo, CancellationToken cancellationToken)
    {
        await using var stream = new MemoryStream(bytes);
        return await SubirStreamCpeAsync(stream, nombreArchivoFisico, nombreArchivo, cancellationToken);
    }

    private async Task<string> SubirCdrZipComoXmlAsync(string rutaArchivo, string nombreArchivo, CancellationToken cancellationToken)
    {
        var bytes = await System.IO.File.ReadAllBytesAsync(rutaArchivo, cancellationToken);
        if (TryExtraerXmlDeZip(bytes, out var xmlBytes, out var xmlNombre))
        {
            return await SubirBytesCpeAsync(xmlBytes, xmlNombre, nombreArchivo, cancellationToken);
        }

        return await SubirBytesCpeAsync(bytes, Path.GetFileName(rutaArchivo), nombreArchivo, cancellationToken);
    }

    private async Task<string> SubirStreamCpeAsync(Stream stream, string nombreArchivoFisico, string nombreArchivo, CancellationToken cancellationToken)
    {
        return await _cpeStorage.SaveAsync(stream, nombreArchivoFisico, cancellationToken);
    }

    private static string ObtenerNombreArchivoCpe(EnviarFacturaRequest request)
    {
        var ruc = request.NRO_DOCUMENTO_EMPRESA?.Trim();
        var tipoDocumento = string.IsNullOrWhiteSpace(request.COD_TIPO_DOCUMENTO)
            ? "01"
            : request.COD_TIPO_DOCUMENTO.Trim();
        var comprobante = request.NRO_COMPROBANTE?.Trim();
        return string.IsNullOrWhiteSpace(ruc) || string.IsNullOrWhiteSpace(comprobante)
            ? string.Empty
            : $"{ruc}-{tipoDocumento}-{comprobante}";
    }

    private static string? BuscarArchivoCpe(int tipoProceso, string nombreArchivo)
    {
        foreach (var directorio in ObtenerDirectoriosCpe(tipoProceso))
        {
            if (string.IsNullOrWhiteSpace(directorio))
            {
                continue;
            }

            try
            {
                var ruta = Path.Combine(directorio, nombreArchivo);
                if (System.IO.File.Exists(ruta))
                {
                    return ruta;
                }
            }
            catch
            {
                // Ignora rutas no accesibles y prueba siguiente candidato.
            }
        }

        return null;
    }

    private static string? BuscarArchivoCpeEnTodosLosProcesos(string nombreArchivo)
    {
        foreach (var tipoProceso in new[] { 3, 2, 1 })
        {
            var ruta = BuscarArchivoCpe(tipoProceso, nombreArchivo);
            if (!string.IsNullOrWhiteSpace(ruta))
            {
                return ruta;
            }
        }

        return null;
    }

    private static IEnumerable<string> ObtenerDirectoriosCpe(int tipoProceso)
    {
        var carpeta = tipoProceso switch
        {
            1 => "PRODUCCION",
            2 => "HOMOLOGACION",
            _ => "BETA"
        };

        var envName = tipoProceso switch
        {
            1 => "CPE_RUTA_PRODUCCION",
            2 => "CPE_RUTA_HOMOLOGACION",
            _ => "CPE_RUTA_BETA"
        };

        var envPath = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            yield return envPath.Trim();
        }

        yield return Path.Combine(AppContext.BaseDirectory, "legacy-cpe", carpeta);

        if (tipoProceso == 2)
        {
            yield return @"D:\CPE\HOMOLOGACION";
        }

        var servidorIp = Environment.GetEnvironmentVariable("CPE_SERVIDOR_IP");
        yield return $@"\\{(string.IsNullOrWhiteSpace(servidorIp) ? "127.0.0.1" : servidorIp.Trim())}\ArchivoSistema\CPE\{carpeta}";
    }

    private static bool TryDecodeBase64(string? base64, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(base64))
        {
            return false;
        }

        var candidato = base64.Trim();
        if (candidato.Length % 4 != 0)
        {
            candidato = candidato.PadRight(candidato.Length + (4 - (candidato.Length % 4)), '=');
        }

        try
        {
            bytes = Convert.FromBase64String(candidato);
            return bytes.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryExtraerXmlDeZip(byte[] zipBytes, out byte[] xmlBytes, out string xmlNombre)
    {
        xmlBytes = Array.Empty<byte>();
        xmlNombre = "cdr.xml";

        try
        {
            using var zipStream = new MemoryStream(zipBytes);
            using var archive = new System.IO.Compression.ZipArchive(zipStream, System.IO.Compression.ZipArchiveMode.Read);
            var entry = archive.Entries.FirstOrDefault(e =>
                !string.IsNullOrWhiteSpace(e.Name) &&
                e.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return false;
            }

            using var entryStream = entry.Open();
            using var xmlStream = new MemoryStream();
            entryStream.CopyTo(xmlStream);
            xmlBytes = xmlStream.ToArray();
            xmlNombre = entry.Name;
            return xmlBytes.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static string SanitizarNombreArchivo(string valor)
    {
        var invalidos = Path.GetInvalidFileNameChars();
        return new string(valor.Select(ch => invalidos.Contains(ch) ? '-' : ch).ToArray());
    }

    private static object NormalizarRespuestaFactura(
        Dictionary<string, string>? respuestaLegacy,
        string? mensajeError = null,
        object? registroBd = null)
    {
        var flgRta = ObtenerValorLegacy(respuestaLegacy, "flg_rta", "0");
        var mensaje = !string.IsNullOrWhiteSpace(mensajeError)
            ? mensajeError
            : ObtenerValorLegacy(respuestaLegacy, "mensaje");
        var codSunat = ObtenerValorLegacy(respuestaLegacy, "cod_sunat");
        var msjSunat = PrimerValor(ObtenerValorLegacy(respuestaLegacy, "msj_sunat"), mensaje);
        var hashCpe = ObtenerValorLegacy(respuestaLegacy, "hash_cpe");
        var hashCdr = ObtenerValorLegacy(respuestaLegacy, "hash_cdr");
        var cdrBase64 = LimpiarBase64(ObtenerValorLegacy(respuestaLegacy, "cdr_base64"));
        var docuIdTexto = registroBd is null ? string.Empty : ObtenerValorNormalizadoRespuesta(registroBd, "docu_id");
        var notaIdTexto = registroBd is null ? string.Empty : ObtenerValorNormalizadoRespuesta(registroBd, "nota_id");
        var accionBd = registroBd is null ? string.Empty : ObtenerValorNormalizadoRespuesta(registroBd, "accion_bd");
        var registroBdOkTexto = registroBd is null ? string.Empty : ObtenerValorNormalizadoRespuesta(registroBd, "ok");
        var pdfUrl = registroBd is null ? string.Empty : ObtenerValorNormalizadoRespuesta(registroBd, "pdf_url");
        var xmlUrl = registroBd is null ? string.Empty : ObtenerValorNormalizadoRespuesta(registroBd, "xml_url");
        var cdrUrl = registroBd is null ? string.Empty : ObtenerValorNormalizadoRespuesta(registroBd, "cdr_url");
        var archivosCpeError = registroBd is null ? string.Empty : ObtenerValorNormalizadoRespuesta(registroBd, "archivos_cpe_error");
        long? docuId = long.TryParse(docuIdTexto, NumberStyles.Integer, CultureInfo.InvariantCulture, out var docuIdValor)
            ? docuIdValor
            : null;
        long? notaId = long.TryParse(notaIdTexto, NumberStyles.Integer, CultureInfo.InvariantCulture, out var notaIdValor)
            ? notaIdValor
            : null;
        bool? registroBdOk = bool.TryParse(registroBdOkTexto, out var registroBdOkValor)
            ? registroBdOkValor
            : null;

        return new
        {
            ok = string.Equals(flgRta, "1", StringComparison.Ordinal),
            flg_rta = flgRta,
            mensaje,
            cod_sunat = codSunat,
            msj_sunat = msjSunat,
            hash_cpe = hashCpe,
            hash_cdr = hashCdr,
            cdr_recibido = !string.IsNullOrWhiteSpace(cdrBase64),
            cdr_base64 = cdrBase64,
            aceptado = string.Equals(flgRta, "1", StringComparison.Ordinal) && EsCodigoFacturaAceptado(codSunat),
            ticket = string.Empty,
            docu_id = docuId,
            nota_id = notaId,
            registro_bd_ok = registroBdOk,
            accion_bd = accionBd,
            pdf_url = pdfUrl,
            xml_url = xmlUrl,
            cdr_url = cdrUrl,
            archivos_cpe_error = archivosCpeError,
            registro_bd = registroBd
        };
    }

    private static bool EsCodigoFacturaAceptado(string? codSunat)
    {
        return string.Equals((codSunat ?? string.Empty).Trim(), "0", StringComparison.Ordinal);
    }

    private static object CrearRespuestaFacturaPendiente(string mensaje)
    {
        return NormalizarRespuestaFactura(
            null,
            mensaje,
            new
            {
                ok = false,
                mensaje = "La factura quedó pendiente de envío o reintento."
            });
    }

    private static bool EsFactura(string? notaDocu)
    {
        return string.Equals((notaDocu ?? string.Empty).Trim(), "FACTURA", StringComparison.OrdinalIgnoreCase);
    }

    private static bool RequiereSerieMaquina(string? documento) =>
        string.Equals((documento ?? string.Empty).Trim(), "BOLETA", StringComparison.OrdinalIgnoreCase) ||
        string.Equals((documento ?? string.Empty).Trim(), "FACTURA", StringComparison.OrdinalIgnoreCase);

    private async Task<string> ObtenerSerieNotaCreditoMaquinaAsync(string? maquina, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(maquina)) return string.Empty;
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString)) return string.Empty;
        await using var con = new SqlConnection(connectionString);
        await using var cmd = new SqlCommand("""
            SELECT COUNT(*) AS Cantidad, MIN(NULLIF(UPPER(LTRIM(RTRIM(SerieNC))), '')) AS SerieNC
            FROM dbo.MAQUINAS
            WHERE UPPER(LTRIM(RTRIM(Maquina))) = UPPER(@Maquina);
            """, con);
        cmd.Parameters.Add("@Maquina", SqlDbType.NVarChar, 140).Value = maquina.Trim();
        await con.OpenAsync(cancellationToken);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.GetInt32(0) != 1) return string.Empty;
        var serie = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
        return EsSerieNotaCreditoValida(serie) ? serie : string.Empty;
    }

    private static bool EsSerieNotaCreditoValida(string serie) =>
        Regex.IsMatch(serie, "^F[A-Z0-9]{3}$", RegexOptions.CultureInvariant);

    private async Task<string> ObtenerSerieMaquinaAsync(
        string maquina,
        string documento,
        CancellationToken cancellationToken)
    {
        var columnaSerie = documento.Trim().ToUpperInvariant() switch
        {
            "BOLETA" => "SerieBoleta",
            _ => "SerieFactura"
        };
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString)) return string.Empty;

        await using var con = new SqlConnection(connectionString);
        await using var cmd = new SqlCommand($"""
            SELECT TOP (1) NULLIF(UPPER(LTRIM(RTRIM({columnaSerie}))), '')
            FROM MAQUINAS
            WHERE UPPER(LTRIM(RTRIM(Maquina))) = UPPER(@Maquina)
              AND NULLIF(LTRIM(RTRIM({columnaSerie})), '') IS NOT NULL;
            """, con);
        cmd.Parameters.AddWithValue("@Maquina", maquina.Trim());
        await con.OpenAsync(cancellationToken);
        return ((await cmd.ExecuteScalarAsync(cancellationToken))?.ToString() ?? string.Empty).Trim();
    }

    private static void AplicarErrorRealForzadoFacturaCrearOrden(EnviarFacturaRequest requestFactura)
    {
        // Forzamos inconsistencia real para que SUNAT/OSE devuelva rechazo real.
        // Tipo documento cliente = RUC (6) pero numero con longitud de DNI (8).
        requestFactura.TIPO_DOCUMENTO_CLIENTE = "6";
        requestFactura.NRO_DOCUMENTO_CLIENTE = "12345678";
        requestFactura.RAZON_SOCIAL_CLIENTE = string.IsNullOrWhiteSpace(requestFactura.RAZON_SOCIAL_CLIENTE)
            ? "CLIENTE PRUEBA ERROR FORZADO"
            : requestFactura.RAZON_SOCIAL_CLIENTE;
    }

    private static bool EsBoleta(string? notaDocu)
    {
        return string.Equals((notaDocu ?? string.Empty).Trim(), "BOLETA", StringComparison.OrdinalIgnoreCase);
    }

    private static long? ExtraerNotaIdDeRegistro(string? resultadoRegistro)
    {
        if (string.IsNullOrWhiteSpace(resultadoRegistro))
        {
            return null;
        }

        var primerSegmento = resultadoRegistro.Split('¬', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (long.TryParse(primerSegmento, NumberStyles.Integer, CultureInfo.InvariantCulture, out var notaId))
        {
            return notaId;
        }

        return null;
    }

    private static string ResolverNumeroComprobanteDesdeRegistro(string? resultadoRegistro, string? numeroOriginal)
    {
        var numeroRegistro = ExtraerSegmentoRegistro(resultadoRegistro, 1);
        if (!string.IsNullOrWhiteSpace(numeroRegistro) && !EsNumeroComprobanteCero(numeroRegistro))
        {
            return numeroRegistro.Trim();
        }

        var numero = (numeroOriginal ?? string.Empty).Trim();
        return string.IsNullOrWhiteSpace(numero) ? "00000001" : numero;
    }

    private static string? ExtraerSegmentoRegistro(string? resultadoRegistro, int indice)
    {
        if (string.IsNullOrWhiteSpace(resultadoRegistro))
        {
            return null;
        }

        var segmentos = resultadoRegistro.Split('¬', StringSplitOptions.TrimEntries);
        return indice >= 0 && indice < segmentos.Length ? segmentos[indice] : null;
    }

    private static bool EsNumeroComprobanteCero(string numero)
    {
        var valor = numero.Trim();
        if (string.IsNullOrWhiteSpace(valor))
        {
            return true;
        }

        foreach (var caracter in valor)
        {
            if (caracter != '0')
            {
                return false;
            }
        }

        return true;
    }

    private static string ObtenerValorNormalizadoRespuesta(object respuesta, string propiedad)
    {
        try
        {
            var json = JsonSerializer.Serialize(respuesta);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty(propiedad, out var valor))
            {
                return string.Empty;
            }

            return valor.ValueKind switch
            {
                JsonValueKind.String => valor.GetString() ?? string.Empty,
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number => valor.ToString(),
                _ => valor.ToString()
            };
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string ExtraerEstadoSunatDesdeResultadoSp(string resultado)
    {
        if (string.IsNullOrWhiteSpace(resultado))
        {
            return string.Empty;
        }

        var partes = resultado.Split('[', 2);
        if (partes.Length < 2 || string.IsNullOrWhiteSpace(partes[1]))
        {
            return string.Empty;
        }

        var detalle = partes[1];
        var filas = detalle.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        foreach (var fila in filas)
        {
            if (!fila.StartsWith("DET|", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var columnas = fila.Split('|');
            if (columnas.Length < 2)
            {
                continue;
            }

            var estadoSunat = (columnas[^1] ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(estadoSunat))
            {
                return estadoSunat;
            }
        }

        return string.Empty;
    }

    private static int ResolverTipoProcesoDesdeCredenciales(CredencialesSunat credenciales)
    {
        return int.TryParse((credenciales.Entorno ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tipoProceso)
            ? tipoProceso
            : TipoProcesoPruebas;
    }

    private CredencialesSunat? AplicarFallbackCredencialesSunat(CredencialesSunat? credenciales)
    {
        var resultado = credenciales ?? new CredencialesSunat();

        resultado.UsuarioSOL = PrimerValor(
            resultado.UsuarioSOL,
            ObtenerConfigOEnv("Cpe:UsuarioSOL", "CPE_USUARIO_SOL", "CPE_USER_SOL"));
        resultado.ClaveSOL = PrimerValor(
            resultado.ClaveSOL,
            ObtenerConfigOEnv("Cpe:ClaveSOL", "CPE_CLAVE_SOL", "CPE_PASS_SOL"));
        resultado.CertificadoPFX = PrimerValor(
            resultado.CertificadoPFX,
            ObtenerConfigOEnv("Cpe:RutaPfx", "Cpe:CertificadoPFX", "CPE_RUTA_PFX", "CPE_PFX_PATH", "CPE_CERTIFICADO_PFX"));
        resultado.ClaveCertificado = PrimerValor(
            resultado.ClaveCertificado,
            ObtenerConfigOEnv("Cpe:ClaveCertificado", "CPE_CLAVE_CERTIFICADO", "CPE_PFX_PASSWORD"));
        resultado.Entorno = PrimerValor(
            resultado.Entorno,
            ObtenerConfigOEnv("Cpe:Entorno", "CPE_ENTORNO", "CPE_TIPO_PROCESO"));

        return TieneAlgunaCredencialSunat(resultado) ? resultado : null;
    }

    private async Task<string?> AplicarConfiguracionCpeDeCompaniaAsync(
        EnviarResumenBoletasRequest request,
        CancellationToken cancellationToken)
    {
        var companiaId = request.COMPANIA_ID.GetValueOrDefault();
        if (companiaId <= 0)
        {
            return "COMPANIA_ID es requerido para obtener la configuración CPE.";
        }

        var companias = await _companias.ListarAsync(page: 1, pageSize: 1000, cancellationToken: cancellationToken);
        var compania = companias.FirstOrDefault(x => x.CompaniaId == companiaId);
        if (compania is null)
        {
            return $"No se encontró la compañía {companiaId} para enviar el resumen.";
        }

        var credenciales = AplicarFallbackCredencialesSunat(
            await _mediator.ObtenerCredencialesSunatAsync(companiaId, cancellationToken));
        if (!TieneCredencialesSunatMinimas(credenciales))
        {
            return "La compañía no tiene credenciales SUNAT/OSE completas.";
        }

        var cpe = credenciales!;
        request.NRO_DOCUMENTO_EMPRESA = compania.CompaniaRUC?.Trim();
        request.RAZON_SOCIAL = compania.CompaniaRazonSocial?.Trim();
        request.CONTRA_FIRMA = cpe.ClaveCertificado?.Trim();
        request.USUARIO_SOL_EMPRESA = cpe.UsuarioSOL?.Trim();
        request.PASS_SOL_EMPRESA = cpe.ClaveSOL?.Trim();
        request.RUTA_PFX = cpe.CertificadoPFX?.Trim();
        request.TIPO_PROCESO = JsonSerializer.SerializeToElement(ResolverTipoProcesoDesdeCredenciales(cpe));
        return null;
    }

    private async Task<string?> AplicarConfiguracionCpeDeCompaniaAsync(
        ConsultarResumenTicketRequest request,
        CancellationToken cancellationToken)
    {
        var companiaId = request.COMPANIA_ID.GetValueOrDefault();
        if (companiaId <= 0)
        {
            return "COMPANIA_ID es requerido para consultar el ticket.";
        }

        var companias = await _companias.ListarAsync(page: 1, pageSize: 1000, cancellationToken: cancellationToken);
        var compania = companias.FirstOrDefault(x => x.CompaniaId == companiaId);
        if (compania is null)
        {
            return $"No se encontró la compañía {companiaId} para consultar el ticket.";
        }

        var cpe = AplicarFallbackCredencialesSunat(
            await _mediator.ObtenerCredencialesSunatAsync(companiaId, cancellationToken));
        if (cpe is null ||
            string.IsNullOrWhiteSpace(compania.CompaniaRUC) ||
            string.IsNullOrWhiteSpace(cpe.UsuarioSOL) ||
            string.IsNullOrWhiteSpace(cpe.ClaveSOL))
        {
            return "La compañía no tiene RUC y credenciales SOL completas para consultar el ticket.";
        }

        request.RUC = compania.CompaniaRUC.Trim();
        request.USUARIO_SOL_EMPRESA = cpe.UsuarioSOL.Trim();
        request.PASS_SOL_EMPRESA = cpe.ClaveSOL.Trim();
        request.TIPO_PROCESO = JsonSerializer.SerializeToElement(ResolverTipoProcesoDesdeCredenciales(cpe));
        return null;
    }

    private static bool TieneCredencialesSunatMinimas(CredencialesSunat? credenciales)
    {
        return credenciales is not null &&
               !string.IsNullOrWhiteSpace(credenciales.UsuarioSOL) &&
               !string.IsNullOrWhiteSpace(credenciales.ClaveSOL) &&
               !string.IsNullOrWhiteSpace(credenciales.CertificadoPFX) &&
               !string.IsNullOrWhiteSpace(credenciales.ClaveCertificado);
    }

    private static bool TieneAlgunaCredencialSunat(CredencialesSunat credenciales)
    {
        return !string.IsNullOrWhiteSpace(credenciales.UsuarioSOL) ||
               !string.IsNullOrWhiteSpace(credenciales.ClaveSOL) ||
               !string.IsNullOrWhiteSpace(credenciales.CertificadoPFX) ||
               !string.IsNullOrWhiteSpace(credenciales.ClaveCertificado) ||
               !string.IsNullOrWhiteSpace(credenciales.Entorno);
    }

    private string ObtenerConfigOEnv(params string[] keys)
    {
        foreach (var key in keys)
        {
            var value = key.Contains(':', StringComparison.Ordinal)
                ? _configuration[key]
                : Environment.GetEnvironmentVariable(key);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return string.Empty;
    }

    private static string? PrimerValor(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

    private static string ObtenerDocumentoCliente(Cliente cliente)
    {
        return !string.IsNullOrWhiteSpace(cliente.ClienteRuc)
            ? cliente.ClienteRuc.Trim()
            : cliente.ClienteDni?.Trim() ?? string.Empty;
    }

    private static string FormatearFechaIso(DateTime? fecha)
    {
        return (fecha ?? DateTime.Today).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static string ResolverFormaPagoFactura(NotaPedido nota)
    {
        var valor = $"{nota.NotaCondicion} {nota.NotaFormaPago}".Trim();
        return valor.Contains("CRED", StringComparison.OrdinalIgnoreCase) ? "Credito" : "Contado";
    }

    private static string NormalizarUnidadMedidaSunat(string? unidadDetalle, string? unidadProducto)
{
    var unidad = string.IsNullOrWhiteSpace(unidadDetalle) ? unidadProducto : unidadDetalle;
    var valor = (unidad ?? string.Empty).Trim().ToUpperInvariant();

    if (string.IsNullOrWhiteSpace(valor))
        return "NIU";

    return valor switch
    {
        "ZZ" => "ZZ",
        "SERVICIO" => "ZZ",
        "SERV" => "ZZ",

        "UND" => "NIU",
        "UNID" => "NIU",
        "UNIDAD" => "NIU",
        "UNIDADES" => "NIU",
        "NIU" => "NIU",

        "CAJA" => "BX",
        "CAJAS" => "BX",
        "BX" => "BX",

        "KG" => "KGM",
        "KILO" => "KGM",
        "KGM" => "KGM",

        "LITRO" => "LTR",
        "LTR" => "LTR",

        _ => "NIU"
    };
}

    private static decimal DecimalMax(decimal left, decimal right)
    {
        return left >= right ? left : right;
    }

    private static bool EsResultadoEdicionExitosa(string? resultado)
    {
        if (string.IsNullOrWhiteSpace(resultado))
        {
            return false;
        }

        var valor = resultado.Trim();
        return string.Equals(valor, "UPDATED", StringComparison.OrdinalIgnoreCase)
               || string.Equals(valor, "true", StringComparison.OrdinalIgnoreCase)
               || string.Equals(valor, "ok", StringComparison.OrdinalIgnoreCase);
    }

    private static bool EsDocumentoConIgv18(string? documento)
    {
        var valor = (documento ?? string.Empty).Trim().ToUpperInvariant();
        return valor is "FACTURA" or "BOLETA";
    }

    private static bool EsTipoDocumentoSunatConIgv18(string? codigoTipoDocumento)
    {
        var codigo = (codigoTipoDocumento ?? string.Empty).Trim();
        return codigo is "01" or "03" or "07" or "08";
    }

    private static TributacionDocumento CalcularTributacionDocumento(string? documento, decimal totalDocumento, decimal icbper)
    {
        return CalcularTributacionDocumento(totalDocumento, icbper, EsDocumentoConIgv18(documento), PorcentajeIgvDefault);
    }

    private static TributacionDocumento CalcularTributacionDocumento(decimal totalDocumento, decimal icbper, bool aplicaIgv, decimal porcentajeIgv)
    {
        var total = DecimalMax(0m, totalDocumento);
        var totalIcbper = DecimalMax(0m, icbper);
        var totalSinIcbper = DecimalMax(0m, total - totalIcbper);

        if (!aplicaIgv || porcentajeIgv <= 0m)
        {
            return new TributacionDocumento
            {
                Total = total,
                SubTotal = totalSinIcbper,
                Igv = 0m,
                Gravada = totalSinIcbper
            };
        }

        var divisor = 1m + (porcentajeIgv / 100m);
        var subTotal = totalSinIcbper / divisor;
        var igv = totalSinIcbper - subTotal;

        return new TributacionDocumento
        {
            Total = total,
            SubTotal = subTotal,
            Igv = igv,
            Gravada = subTotal
        };
    }

    private static void AplicarReglaTributariaDocumento(NotaPedido nota, IReadOnlyList<DetalleNota> detalles)
    {
        var totalIcbper = nota.ICBPER ?? 0m;
        var totalDetalle = detalles.Sum(x => x.DetalleImporte ?? 0m);
        var totalDocumento = nota.NotaTotal ?? (totalDetalle + totalIcbper);
        var calculo = CalcularTributacionDocumento(nota.NotaDocu, totalDocumento, totalIcbper);

        nota.NotaTotal = calculo.Total;
        nota.NotaSubtotal = calculo.SubTotal;
        nota.NotaPagar ??= calculo.Total;
    }

    private static decimal SumarImporteDetalleJson(JArray? detalleArray, JObject? detalleObjeto)
    {
        decimal total = 0m;

        if (detalleArray is not null)
        {
            foreach (var item in detalleArray)
            {
                total += ObtenerDecimalDesdeToken(item?["importe"] ?? item?["DetalleImporte"]);
            }

            return total;
        }

        if (detalleObjeto is null)
        {
            return total;
        }

        foreach (var property in detalleObjeto.Properties())
        {
            total += ObtenerDecimalDesdeToken(property.Value?["importe"] ?? property.Value?["DetalleImporte"]);
        }

        return total;
    }

    private static decimal ObtenerDecimalDesdeToken(JToken? token)
    {
        if (token is null)
        {
            return 0m;
        }

        if (decimal.TryParse(token.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var valueInvariant))
        {
            return valueInvariant;
        }

        return decimal.TryParse(token.ToString(), NumberStyles.Any, CultureInfo.CurrentCulture, out var valueCurrent)
            ? valueCurrent
            : 0m;
    }

    private static void AplicarCalculoTributarioParaEnvio(EnviarFacturaRequest request)
    {
        request.detalle ??= new List<EnviarFacturaDetalleRequest>();
        if (request.detalle.Count == 0)
        {
            request.SUB_TOTAL ??= 0m;
            request.TOTAL_GRAVADAS ??= 0m;
            request.TOTAL_IGV ??= 0m;
            request.TOTAL ??= request.TOTAL_ICBPER ?? 0m;
            return;
        }

        var porcentajeIgv = request.POR_IGV ?? PorcentajeIgvDefault;
        request.POR_IGV = porcentajeIgv;

        foreach (var item in request.detalle)
        {
            item.item ??= 0;
            item.cantidad ??= 0m;
            item.codTipoOperacion = string.IsNullOrWhiteSpace(item.codTipoOperacion) ? "10" : item.codTipoOperacion.Trim();
            if (!item.importe.HasValue && item.cantidad > 0 && item.precio.HasValue)
            {
                item.importe = item.cantidad.Value * item.precio.Value;
            }

            if (!item.importe.HasValue && item.cantidad > 0 && item.precioSinImpuesto.HasValue)
            {
                item.importe = item.cantidad.Value * item.precioSinImpuesto.Value;
            }

            if (!item.precio.HasValue && item.cantidad > 0 && item.importe.HasValue)
            {
                item.precio = item.importe.Value / item.cantidad.Value;
            }

            item.importe ??= 0m;
            item.precio ??= 0m;
            item.igv ??= 0m;
            item.subTotal ??= 0m;
            item.precioSinImpuesto ??= 0m;
            item.descuento ??= 0m;
            item.isc ??= 0m;
        }

        request.TOTAL_ICBPER ??= request.detalle.Sum(x => Convert.ToDecimal(x.impuestoIcbper ?? 0d));
        request.TOTAL_ISC ??= request.detalle.Sum(x => x.isc ?? 0m);
        request.TOTAL_OTR_IMP ??= 0m;
        request.TOTAL_GRATUITAS ??= 0m;
        request.TOTAL_DESCUENTO ??= request.detalle.Sum(x => x.descuento ?? 0m);

        var totalBrutoDetalle = request.detalle.Sum(x => x.importe ?? 0m);
        request.TOTAL ??= totalBrutoDetalle + (request.TOTAL_ICBPER ?? 0m);

        var totalDocumento = request.TOTAL ?? 0m;
        var totalIcbper = request.TOTAL_ICBPER ?? 0m;
        var totalSinIcbper = DecimalMax(0m, totalDocumento - totalIcbper);
        var aplicaIgv = EsTipoDocumentoSunatConIgv18(request.COD_TIPO_DOCUMENTO);

        var detalleGravado = new List<EnviarFacturaDetalleRequest>();
        decimal totalExonerado = 0m;
        decimal totalInafecto = 0m;
        decimal totalExportacion = 0m;

        foreach (var item in request.detalle)
        {
            var operacion = (item.codTipoOperacion ?? "10").Trim();
            var importeBruto = item.importe ?? 0m;

            switch (operacion)
            {
                case "20":
                    totalExonerado += importeBruto;
                    break;
                case "30":
                    totalInafecto += importeBruto;
                    break;
                case "40":
                    totalExportacion += importeBruto;
                    break;
                default:
                    detalleGravado.Add(item);
                    break;
            }
        }

        var totalNoGravado = totalExonerado + totalInafecto + totalExportacion;
        var totalGravadoConIgv = DecimalMax(0m, totalSinIcbper - totalNoGravado);
        var calculoGravado = CalcularTributacionDocumento(totalGravadoConIgv, 0m, aplicaIgv, porcentajeIgv);
        var sumaBrutaGravada = detalleGravado.Sum(x => x.importe ?? 0m);

        decimal restanteBruto = totalGravadoConIgv;
        decimal restanteSubTotal = calculoGravado.SubTotal;
        decimal restanteIgv = calculoGravado.Igv;

        for (var i = 0; i < detalleGravado.Count; i++)
        {
            var item = detalleGravado[i];
            var cantidad = item.cantidad ?? 0m;
            var brutoOriginal = item.importe ?? 0m;
            var esUltimo = i == detalleGravado.Count - 1;

            var importeBrutoLinea = esUltimo
                ? restanteBruto
                : (sumaBrutaGravada > 0m ? totalGravadoConIgv * (brutoOriginal / sumaBrutaGravada) : 0m);

            if (importeBrutoLinea < 0m)
            {
                importeBrutoLinea = 0m;
            }

            var subTotalLinea = esUltimo
                ? restanteSubTotal
                : (aplicaIgv && porcentajeIgv > 0m
                    ? importeBrutoLinea / (1m + (porcentajeIgv / 100m))
                    : importeBrutoLinea);

            var igvLinea = esUltimo
                ? restanteIgv
                : (aplicaIgv ? (importeBrutoLinea - subTotalLinea) : 0m);

            item.importe = subTotalLinea;
            item.igv = igvLinea;
            item.subTotal = subTotalLinea;
            item.precioSinImpuesto = cantidad > 0m ? subTotalLinea / cantidad : subTotalLinea;
            item.precio = cantidad > 0m ? importeBrutoLinea / cantidad : (item.precio ?? 0m);
            item.biIsc ??= subTotalLinea;

            restanteBruto -= importeBrutoLinea;
            restanteSubTotal -= subTotalLinea;
            restanteIgv -= igvLinea;
        }

        foreach (var item in request.detalle.Where(x => !detalleGravado.Contains(x)))
        {
            var importeBruto = item.importe ?? 0m;
            var cantidad = item.cantidad ?? 0m;
            item.igv = 0m;
            item.subTotal = importeBruto;
            item.precioSinImpuesto = cantidad > 0m ? importeBruto / cantidad : importeBruto;
            item.precio = cantidad > 0m ? importeBruto / cantidad : (item.precio ?? 0m);
            item.importe = importeBruto;
            item.biIsc ??= importeBruto;
        }

        request.TOTAL_GRAVADAS = request.detalle
            .Where(x => string.Equals((x.codTipoOperacion ?? string.Empty).Trim(), "10", StringComparison.Ordinal))
            .Sum(x => x.importe ?? 0m);
        request.TOTAL_EXONERADAS = request.detalle
            .Where(x => string.Equals((x.codTipoOperacion ?? string.Empty).Trim(), "20", StringComparison.Ordinal))
            .Sum(x => x.importe ?? 0m);
        request.TOTAL_INAFECTA = request.detalle
            .Where(x => string.Equals((x.codTipoOperacion ?? string.Empty).Trim(), "30", StringComparison.Ordinal))
            .Sum(x => x.importe ?? 0m);
        request.TOTAL_EXPORTACION = request.detalle
            .Where(x => string.Equals((x.codTipoOperacion ?? string.Empty).Trim(), "40", StringComparison.Ordinal))
            .Sum(x => x.importe ?? 0m);
        request.TOTAL_IGV = request.detalle.Sum(x => x.igv ?? 0m);
        request.SUB_TOTAL = request.detalle.Sum(x => x.importe ?? 0m);

        request.TOTAL = (request.SUB_TOTAL ?? 0m)
            + (request.TOTAL_IGV ?? 0m)
            + (request.TOTAL_ISC ?? 0m)
            + (request.TOTAL_ICBPER ?? 0m)
            + (request.TOTAL_OTR_IMP ?? 0m);

        NormalizarEscalaSunat(request);

        // El redondeo por línea debe conservar la base e IGV del documento.
        var diferenciaBase = RedondearSunat(
            calculoGravado.SubTotal + totalNoGravado - (request.SUB_TOTAL ?? 0m),
            DecimalesSunatMonto);
        var diferenciaIgv = RedondearSunat(
            calculoGravado.Igv - (request.TOTAL_IGV ?? 0m),
            DecimalesSunatMonto);
        var lineaAjusteRedondeo = detalleGravado
            .LastOrDefault(item =>
                diferenciaBase >= 0m || (item.importe ?? 0m) + diferenciaBase > 0m)
            ?? detalleGravado.LastOrDefault();
        if (lineaAjusteRedondeo is not null && (diferenciaBase != 0m || diferenciaIgv != 0m))
        {
            lineaAjusteRedondeo.importe = (lineaAjusteRedondeo.importe ?? 0m) + diferenciaBase;
            lineaAjusteRedondeo.subTotal = lineaAjusteRedondeo.importe;
            lineaAjusteRedondeo.igv = (lineaAjusteRedondeo.igv ?? 0m) + diferenciaIgv;
            var cantidad = lineaAjusteRedondeo.cantidad ?? 0m;
            lineaAjusteRedondeo.precioSinImpuesto = cantidad > 0m
                ? lineaAjusteRedondeo.importe / cantidad
                : lineaAjusteRedondeo.importe;
            lineaAjusteRedondeo.precio = cantidad > 0m
                ? ((lineaAjusteRedondeo.importe ?? 0m) + (lineaAjusteRedondeo.igv ?? 0m)) / cantidad
                : (lineaAjusteRedondeo.importe ?? 0m) + (lineaAjusteRedondeo.igv ?? 0m);
            NormalizarEscalaSunat(request);
        }

        if (string.IsNullOrWhiteSpace(request.TOTAL_LETRAS))
        {
            request.TOTAL_LETRAS = Letras.enletras((request.TOTAL ?? 0m).ToString("N2", CultureInfo.InvariantCulture)) + " SOLES";
        }
    }

    private static void NormalizarEscalaSunat(EnviarFacturaRequest request)
    {
        request.detalle ??= new List<EnviarFacturaDetalleRequest>();

        foreach (var item in request.detalle)
        {
            item.cantidad = item.cantidad.HasValue
                ? RedondearSunat(item.cantidad.Value, DecimalesSunatPrecioUnitario)
                : null;
            item.precio = item.precio.HasValue
                ? RedondearSunat(item.precio.Value, DecimalesSunatPrecioUnitario)
                : null;
            item.precioSinImpuesto = item.precioSinImpuesto.HasValue
                ? RedondearSunat(item.precioSinImpuesto.Value, DecimalesSunatPrecioUnitario)
                : null;
            item.importe = item.importe.HasValue
                ? RedondearSunat(item.importe.Value, DecimalesSunatMonto)
                : null;
            item.subTotal = item.subTotal.HasValue
                ? RedondearSunat(item.subTotal.Value, DecimalesSunatMonto)
                : null;
            item.igv = item.igv.HasValue
                ? RedondearSunat(item.igv.Value, DecimalesSunatPrecioUnitario)
                : null;
            item.biIsc = item.biIsc.HasValue
                ? RedondearSunat(item.biIsc.Value, DecimalesSunatMonto)
                : null;
            item.isc = item.isc.HasValue
                ? RedondearSunat(item.isc.Value, DecimalesSunatMonto)
                : null;
            item.descuento = item.descuento.HasValue
                ? RedondearSunat(item.descuento.Value, DecimalesSunatMonto)
                : null;
        }

        request.TOTAL_GRAVADAS = RedondearSunat(request.detalle
            .Where(x => string.Equals((x.codTipoOperacion ?? string.Empty).Trim(), "10", StringComparison.Ordinal))
            .Sum(x => x.importe ?? 0m), DecimalesSunatMonto);
        request.TOTAL_EXONERADAS = RedondearSunat(request.detalle
            .Where(x => string.Equals((x.codTipoOperacion ?? string.Empty).Trim(), "20", StringComparison.Ordinal))
            .Sum(x => x.importe ?? 0m), DecimalesSunatMonto);
        request.TOTAL_INAFECTA = RedondearSunat(request.detalle
            .Where(x => string.Equals((x.codTipoOperacion ?? string.Empty).Trim(), "30", StringComparison.Ordinal))
            .Sum(x => x.importe ?? 0m), DecimalesSunatMonto);
        request.TOTAL_EXPORTACION = RedondearSunat(request.detalle
            .Where(x => string.Equals((x.codTipoOperacion ?? string.Empty).Trim(), "40", StringComparison.Ordinal))
            .Sum(x => x.importe ?? 0m), DecimalesSunatMonto);
        request.TOTAL_IGV = RedondearSunat(request.detalle.Sum(x => x.igv ?? 0m), DecimalesSunatMonto);
        request.TOTAL_ISC = RedondearSunat(request.detalle.Sum(x => x.isc ?? 0m), DecimalesSunatMonto);
        request.SUB_TOTAL = RedondearSunat(request.detalle.Sum(x => x.importe ?? 0m), DecimalesSunatMonto);
        request.TOTAL_DESCUENTO = RedondearSunat(request.TOTAL_DESCUENTO ?? request.detalle.Sum(x => x.descuento ?? 0m), DecimalesSunatMonto);
        request.TOTAL_ICBPER = RedondearSunat(request.TOTAL_ICBPER ?? request.detalle.Sum(x => Convert.ToDecimal(x.impuestoIcbper ?? 0d)), DecimalesSunatMonto);
        request.TOTAL_OTR_IMP = RedondearSunat(request.TOTAL_OTR_IMP ?? 0m, DecimalesSunatMonto);
        request.TOTAL_GRATUITAS = RedondearSunat(request.TOTAL_GRATUITAS ?? 0m, DecimalesSunatMonto);

        request.TOTAL = RedondearSunat((request.SUB_TOTAL ?? 0m)
            + (request.TOTAL_IGV ?? 0m)
            + (request.TOTAL_ISC ?? 0m)
            + (request.TOTAL_ICBPER ?? 0m)
            + (request.TOTAL_OTR_IMP ?? 0m), DecimalesSunatMonto);
    }

    private static decimal RedondearSunat(decimal value, int decimales)
    {
        return Math.Round(value, decimales, MidpointRounding.AwayFromZero);
    }

    private async Task ActualizarTributacionPostEdicionAsync(NotaPedido nota, IReadOnlyList<DetalleNota> detalles, CancellationToken cancellationToken)
    {
        if (nota.NotaId <= 0)
        {
            return;
        }

        try
        {
            var connectionString = _configuration.GetConnectionString("DefaultConnection");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                return;
            }

            var totalIcbper = nota.ICBPER ?? 0m;
            var totalDetalle = detalles.Sum(x => x.DetalleImporte ?? 0m);
            var totalDocumento = nota.NotaTotal ?? (totalDetalle + totalIcbper);
            var calculo = CalcularTributacionDocumento(nota.NotaDocu, totalDocumento, totalIcbper);

            await using var con = new SqlConnection(connectionString);
            await con.OpenAsync(cancellationToken);

            const string sqlNota = """
                UPDATE NotaPedido
                SET NotaSubtotal = @NotaSubtotal,
                    NotaTotal = @NotaTotal,
                    ICBPER = @ICBPER,
                    NotaPagar = CASE WHEN ISNULL(NotaPagar, 0) = 0 THEN @NotaTotal ELSE NotaPagar END
                WHERE NotaId = @NotaId;
                """;

            await using (var cmdNota = new SqlCommand(sqlNota, con))
            {
                cmdNota.Parameters.AddWithValue("@NotaId", nota.NotaId);
                cmdNota.Parameters.AddWithValue("@NotaSubtotal", calculo.SubTotal);
                cmdNota.Parameters.AddWithValue("@NotaTotal", calculo.Total);
                cmdNota.Parameters.AddWithValue("@ICBPER", totalIcbper);
                await cmdNota.ExecuteNonQueryAsync(cancellationToken);
            }

            const string sqlDocumentoVenta = """
                UPDATE DocumentoVenta
                SET DocuSubTotal = @DocuSubTotal,
                    DocuIgv = @DocuIgv,
                    DocuGravada = @DocuGravada,
                    DocuDescuento = @DocuDescuento,
                    ICBPER = @ICBPER,
                    DocuTotal = @DocuTotal
                WHERE NotaId = @NotaId
                  AND TipoCodigo IN ('01', '03');
                """;

            await using var cmdDocu = new SqlCommand(sqlDocumentoVenta, con);
            cmdDocu.Parameters.AddWithValue("@NotaId", nota.NotaId);
            cmdDocu.Parameters.AddWithValue("@DocuSubTotal", calculo.SubTotal);
            cmdDocu.Parameters.AddWithValue("@DocuIgv", calculo.Igv);
            cmdDocu.Parameters.AddWithValue("@DocuGravada", calculo.Gravada);
            cmdDocu.Parameters.AddWithValue("@DocuDescuento", nota.NotaDescuento ?? 0m);
            cmdDocu.Parameters.AddWithValue("@ICBPER", totalIcbper);
            cmdDocu.Parameters.AddWithValue("@DocuTotal", calculo.Total);
            await cmdDocu.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo ajustar la cabecera tributaria tras editar la nota {NotaId}.", nota.NotaId);
        }
    }

    private async Task<UbigeoInfo?> ObtenerUbigeoAsync(string? codigoUbigeo, CancellationToken cancellationToken)
    {
        var codigo = (codigoUbigeo ?? string.Empty).Trim();
        if (codigo.Length != 6)
        {
            return null;
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return null;
        }

        var dep = codigo[..2];
        var prov = codigo.Substring(2, 2);
        var dist = codigo.Substring(4, 2);

        const string sql = """
            SELECT IdDepa, IdProv, IdDist, Nombre
            FROM Ubigeo
            WHERE IdDepa = @IdDepa
              AND (
                    (IdProv = '00' AND IdDist = '00')
                 OR (IdProv = @IdProv AND IdDist = '00')
                 OR (IdProv = @IdProv AND IdDist = @IdDist)
              );
            """;

        await using var con = new SqlConnection(connectionString);
        await using var cmd = new SqlCommand(sql, con);
        cmd.Parameters.AddWithValue("@IdDepa", dep);
        cmd.Parameters.AddWithValue("@IdProv", prov);
        cmd.Parameters.AddWithValue("@IdDist", dist);

        await con.OpenAsync(cancellationToken);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        string? departamento = null;
        string? provincia = null;
        string? distrito = null;

        while (await reader.ReadAsync(cancellationToken))
        {
            var idProv = reader["IdProv"]?.ToString()?.Trim();
            var idDist = reader["IdDist"]?.ToString()?.Trim();
            var nombre = reader["Nombre"]?.ToString()?.Trim();
            if (string.IsNullOrWhiteSpace(nombre))
            {
                continue;
            }

            if (idProv == "00" && idDist == "00")
            {
                departamento = nombre;
            }
            else if (idDist == "00")
            {
                provincia = nombre;
            }
            else
            {
                distrito = nombre;
            }
        }

        if (string.IsNullOrWhiteSpace(departamento) &&
            string.IsNullOrWhiteSpace(provincia) &&
            string.IsNullOrWhiteSpace(distrito))
        {
            return null;
        }

        return new UbigeoInfo(
            codigo,
            departamento ?? string.Empty,
            provincia ?? string.Empty,
            distrito ?? string.Empty);
    }

    private static string NormalizarFormaPago(string? formaPago)
    {
        var valor = (formaPago ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(valor))
        {
            return "Contado";
        }

        return valor.Equals("contado", StringComparison.OrdinalIgnoreCase)
            ? "Contado"
            : valor.Equals("credito", StringComparison.OrdinalIgnoreCase)
                ? "Credito"
                : valor;
    }

    private static string InferirTipoDocumentoCliente(string? tipoDocumentoCliente, string? nroDocumentoCliente)
    {
        if (!string.IsNullOrWhiteSpace(tipoDocumentoCliente))
        {
            return tipoDocumentoCliente.Trim();
        }

        var nro = (nroDocumentoCliente ?? string.Empty).Trim();
        if (nro.Length == 11)
        {
            return "6";
        }

        if (nro.Length == 8)
        {
            return "1";
        }

        return string.Empty;
    }

    private static bool EsRucPeruValido(string? ruc)
    {
        var valor = (ruc ?? string.Empty).Trim();
        if (valor.Length != 11 || !valor.All(char.IsDigit))
        {
            return false;
        }

        var pesos = new[] { 5, 4, 3, 2, 7, 6, 5, 4, 3, 2 };
        var suma = 0;
        for (var i = 0; i < pesos.Length; i++)
        {
            suma += (valor[i] - '0') * pesos[i];
        }

        var digito = 11 - (suma % 11);
        digito = digito == 10 ? 0 : digito == 11 ? 1 : digito;
        return digito == valor[10] - '0';
    }

    private static int ResolverEstadoResumen(EnviarResumenBoletasRequest request)
    {
        if (request.STATUS.HasValue)
        {
            return request.STATUS.Value == 3 ? 3 : 1;
        }

        var primerEstado = request.detalle?
            .Select(x => x?.statu)
            .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));

        if (int.TryParse(primerEstado?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var estado))
        {
            return estado == 3 ? 3 : 1;
        }

        return 1;
    }

    private static string ResolverRangoNumeros(EnviarResumenBoletasRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.RANGO_NUMEROS))
        {
            var rango = request.RANGO_NUMEROS.Trim();
            var extremos = Regex.Split(rango, @"\s+al\s+", RegexOptions.IgnoreCase);
            if (extremos.Length == 1)
            {
                var rangoLegacy = Regex.Match(rango, @"^(.+?-\d+)-(.+?-\d+)$");
                if (rangoLegacy.Success)
                {
                    extremos = new[] { rangoLegacy.Groups[1].Value, rangoLegacy.Groups[2].Value };
                }
            }

            if (extremos.Length <= 2 && extremos.All(EsComprobante))
            {
                var primero = FormatearComprobante(extremos[0]);
                var ultimo = FormatearComprobante(extremos.Length == 2 ? extremos[1] : extremos[0]);
                return $"{primero} al {ultimo}";
            }

            return rango;
        }

        var comprobantes = (request.detalle ?? new List<EnviarResumenBoletasDetalleRequest>())
            .Where(x => !string.IsNullOrWhiteSpace(x?.nroComprobante))
            .Select(x => x!.nroComprobante!.Trim())
            .ToList();

        if (comprobantes.Count == 0) return string.Empty;
        var primeroDetalle = FormatearComprobante(comprobantes[0]);
        var ultimoDetalle = FormatearComprobante(comprobantes[^1]);
        return $"{primeroDetalle} al {ultimoDetalle}";
    }

    private static bool EsComprobante(string valor) => Regex.IsMatch(valor.Trim(), @"^.+?-\d+$");

    private static string FormatearComprobante(string valor)
    {
        var match = Regex.Match(valor.Trim(), @"^(.+?)-(\d+)$");
        if (!match.Success) return valor.Trim();
        var serieOriginal = match.Groups[1].Value;
        var serie = serieOriginal.Replace("0", "");
        if (string.IsNullOrEmpty(serie)) serie = serieOriginal;
        var numero = long.TryParse(match.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed.ToString(CultureInfo.InvariantCulture)
            : match.Groups[2].Value.TrimStart('0');
        return $"{serie}-{(string.IsNullOrEmpty(numero) ? "0" : numero)}";
    }

    private static string ResolverTicketRespuestaLegacy(Dictionary<string, string>? respuestaLegacy)
    {
        var ticketDirecto = ObtenerValorLegacy(respuestaLegacy, "ticket");
        if (!string.IsNullOrWhiteSpace(ticketDirecto))
        {
            return ticketDirecto;
        }

        var flgRta = ObtenerValorLegacy(respuestaLegacy, "flg_rta", "0");
        var codSunat = ObtenerValorLegacy(respuestaLegacy, "cod_sunat");
        var msjSunat = ObtenerValorLegacy(respuestaLegacy, "msj_sunat");
        return string.Equals(flgRta, "1", StringComparison.Ordinal) && string.IsNullOrWhiteSpace(codSunat)
            ? msjSunat
            : string.Empty;
    }

    private static string FormatearDecimalListaOrden(decimal valor)
    {
        return FormatDecimalSinRedondeo(valor);
    }

    private static string FormatearDecimalListaOrden(decimal valor, int decimales)
    {
        _ = decimales;
        return FormatDecimalSinRedondeo(valor);
    }

    private static bool EsDocumentoAceptadoParaBajaBoleta(NotaCreditoOrigenBd origen)
    {
        return string.Equals(origen.EstadoSunat, "ENVIADO", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(origen.EstadoSunat, "ACEPTADO", StringComparison.OrdinalIgnoreCase);
    }

    private static bool EsPagoVariosPagado(NotaCreditoOrigenBd origen)
    {
        return string.Equals(origen.Condicion, "PAGO/VARIOS", StringComparison.OrdinalIgnoreCase) &&
               string.Equals(origen.NotaEstado, "CANCELADO", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<string?> ObtenerBloqueoAnulacionConfiguradaAsync(
        NotaCreditoOrigenBd origen,
        CancellationToken cancellationToken)
    {
        int? diasConfigurados = null;
        var excluirDomingos = true;
        if (origen.CompaniaId > 0 && (origen.TipoCodigo == "01" || origen.TipoCodigo == "03"))
        {
            const string sql = """
                SELECT i.Descripcion, i.ValorNum
                FROM dbo.Indicador i
                LEFT JOIN dbo.Indicador padre
                  ON padre.Id = i.IdIndicador
                 AND padre.CompaniaId = i.CompaniaId
                 AND padre.Area = 'VENTAS'
                 AND padre.TipoIndicador = 0
                 AND padre.IdIndicador IS NULL
                 AND padre.Descripcion = 'CONFIGURACION_VENTAS'
                WHERE i.CompaniaId = @CompaniaId
                  AND i.Area = 'VENTAS'
                  AND i.TipoIndicador IN (1, 2)
                  AND padre.Id IS NOT NULL
                  AND i.Descripcion IN (
                      'DIAS_ANULACION_BOLETA',
                      'DIAS_ANULACION_FACTURA',
                      'ANULACION_EXCLUIR_DOMINGOS')
                ORDER BY i.Id;
                """;
            try
            {
                await using var con = new SqlConnection(_configuration.GetConnectionString("DefaultConnection"));
                await using var cmd = new SqlCommand(sql, con);
                cmd.Parameters.AddWithValue("@CompaniaId", origen.CompaniaId);
                await con.OpenAsync(cancellationToken);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    if (reader.IsDBNull(1)) continue;
                    var clave = reader.GetString(0);
                    var valor = reader.GetInt32(1);
                    if (((clave == "DIAS_ANULACION_BOLETA" && origen.TipoCodigo == "03") ||
                         (clave == "DIAS_ANULACION_FACTURA" && origen.TipoCodigo == "01")) &&
                        valor is >= 0 and <= 365)
                    {
                        diasConfigurados = valor;
                    }
                    else if (clave == "ANULACION_EXCLUIR_DOMINGOS" && valor is 0 or 1)
                    {
                        excluirDomingos = valor == 1;
                    }
                }
            }
            catch (SqlException ex) when (ex.Number == 208)
            {
                // Base aún sin la tabla Indicador: conservar la regla vigente.
            }
        }

        return ReglasAnulacionDocumento.ObtenerBloqueo(
            origen.TipoCodigo, origen.Emision, ObtenerAhoraCpe(), diasConfigurados, excluirDomingos);
    }

    private static string ConstruirListaOrdenAnulacionBoleta(NotaCreditoOrigenBd origen)
    {
        var usuario = string.IsNullOrWhiteSpace(origen.Usuario) ? "SYSTEM" : origen.Usuario.Trim();
        var comprobante = $"{origen.Serie}-{origen.Numero}".Trim('-');
        var concepto = string.IsNullOrWhiteSpace(origen.NotaConcepto)
            ? "VENTA"
            : origen.NotaConcepto.Trim();
        var documentoCliente = !string.IsNullOrWhiteSpace(origen.ClienteDni)
            ? origen.ClienteDni.Trim()
            : origen.ClienteRuc.Trim();

        var cabecera = string.Join("|", new[]
        {
            origen.DocuId.ToString(CultureInfo.InvariantCulture),
            origen.NotaId.ToString(CultureInfo.InvariantCulture),
            SanitizarCampoListaOrden(usuario),
            SanitizarCampoListaOrden(concepto),
            SanitizarCampoListaOrden(comprobante),
            SanitizarCampoListaOrden(origen.ClienteRazon),
            SanitizarCampoListaOrden(documentoCliente),
            string.Empty,
            "03"
        });

        var detalle = string.Join(";", origen.Detalles.Select(item => string.Join("|", new[]
        {
            item.IdProducto.ToString(CultureInfo.InvariantCulture),
            FormatearDecimalListaOrden(item.Cantidad),
            FormatearDecimalListaOrden(item.Costo)
        })));

        return $"{cabecera}[{detalle}";
    }

    private static EnviarResumenBoletasRequest NormalizarRequestParaBaja(EnviarResumenBoletasRequest request)
    {
        request.STATUS = 3;
        var modoEnvio = ResolverModoEnvioBaja(request);

        if (modoEnvio == ModoEnvioBaja.ResumenBoletas)
        {
            request.CODIGO = "RC";
        }
        else if (modoEnvio == ModoEnvioBaja.ComunicacionBaja)
        {
            request.CODIGO = "RA";
        }

        if (string.IsNullOrWhiteSpace(request.FECHA_DOCUMENTO))
        {
            request.FECHA_DOCUMENTO = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        if (string.IsNullOrWhiteSpace(request.SERIE))
        {
            request.SERIE = ResolverSerieDesdeFecha(request.FECHA_DOCUMENTO);
        }

        if (request.detalle is null)
        {
            request.detalle = new List<EnviarResumenBoletasDetalleRequest>();
            return request;
        }

        for (var i = 0; i < request.detalle.Count; i++)
        {
            var item = request.detalle[i];
            if (item is null)
            {
                continue;
            }

            item.item ??= i + 1;
            item.statu = "3";
            if (string.IsNullOrWhiteSpace(item.tipoComprobante)) item.tipoComprobante = "03";
            if (modoEnvio == ModoEnvioBaja.ResumenBoletas)
            {
                if (string.IsNullOrWhiteSpace(item.tipoDocumento)) item.tipoDocumento = "1";
                if (string.IsNullOrWhiteSpace(item.nroDocumento)) item.nroDocumento = "00000000";
                if (string.IsNullOrWhiteSpace(item.codMoneda)) item.codMoneda = "PEN";
                item.descripcion ??= "ANULACION DE BOLETA";
            }
            else
            {
                if (string.IsNullOrWhiteSpace(item.descripcion)) item.descripcion = "ANULACION DE DOCUMENTO";
            }
        }

        return request;
    }

    private static ModoEnvioBaja ResolverModoEnvioBaja(EnviarResumenBoletasRequest request)
    {
        var detalles = request.detalle?
            .Where(x => x is not null)
            .ToList() ?? new List<EnviarResumenBoletasDetalleRequest>();

        if (detalles.Count == 0)
        {
            return ModoEnvioBaja.ResumenBoletas;
        }

        var tieneBoletas = detalles.Any(x => string.Equals((x.tipoComprobante ?? string.Empty).Trim(), "03", StringComparison.Ordinal));
        var tieneOtros = detalles.Any(x => !string.IsNullOrWhiteSpace(x.tipoComprobante) &&
                                           !string.Equals(x.tipoComprobante.Trim(), "03", StringComparison.Ordinal));

        if (tieneBoletas && tieneOtros)
        {
            return ModoEnvioBaja.MezclaNoSoportada;
        }

        return tieneBoletas ? ModoEnvioBaja.ResumenBoletas : ModoEnvioBaja.ComunicacionBaja;
    }

    private static string ResolverSerieBaja(EnviarResumenBoletasRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.SERIE))
        {
            return request.SERIE.Trim();
        }

        return ResolverSerieDesdeFecha(request.FECHA_DOCUMENTO);
    }

    private static string ResolverSerieDesdeFecha(string? fechaTexto)
    {
        if (DateTime.TryParseExact(
                fechaTexto?.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var fecha))
        {
            return fecha.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        }

        return DateTime.Today.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    }

    private static (string Serie, string Numero) ResolverSerieNumeroBaja(EnviarResumenBoletasDetalleRequest detalle)
    {
        var serie = (detalle.serie ?? string.Empty).Trim();
        var numero = (detalle.numero ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(serie) && !string.IsNullOrWhiteSpace(numero))
        {
            return (serie, numero);
        }

        var nroComprobante = (detalle.nroComprobante ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(nroComprobante))
        {
            return (serie, numero);
        }

        var separador = nroComprobante.IndexOf('-', StringComparison.Ordinal);
        if (separador <= 0 || separador >= nroComprobante.Length - 1)
        {
            return (serie, numero);
        }

        return (
            nroComprobante[..separador].Trim(),
            nroComprobante[(separador + 1)..].Trim());
    }

    private static string ResolverDescripcionBaja(EnviarResumenBoletasDetalleRequest detalle)
    {
        if (!string.IsNullOrWhiteSpace(detalle.descripcion))
        {
            return detalle.descripcion.Trim();
        }

        return "ANULACION DE DOCUMENTO";
    }

    private async Task<string?> ConstruirListaOrdenNotaCreditoDesdeBdAsync(
        EnviarFacturaRequest request,
        string codSunat,
        string mensajeSunat,
        string hashCpe,
        CancellationToken cancellationToken)
    {
        var origen = await ObtenerOrigenNotaCreditoDesdeBdAsync(request, cancellationToken);
        if (origen is null || origen.Detalles.Count == 0)
        {
            return null;
        }

        var (serieNc, numeroNc) = SepararSerieNumeroComprobante(request.NRO_COMPROBANTE);
        if (string.IsNullOrWhiteSpace(serieNc) || string.IsNullOrWhiteSpace(numeroNc))
        {
            return null;
        }

        var fechaDocumento = DateTime.TryParseExact(
            request.FECHA_DOCUMENTO?.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var fechaDoc)
            ? fechaDoc
            : DateTime.Today;

        var subTotal = request.SUB_TOTAL ?? origen.SubTotal;
        var igv = request.TOTAL_IGV ?? origen.Igv;
        var total = request.TOTAL ?? origen.Total;
        var gravada = request.TOTAL_GRAVADAS ?? (subTotal > 0m ? subTotal : origen.Gravada);
        var descuento = request.TOTAL_DESCUENTO ?? origen.Descuento;
        var icbper = request.TOTAL_ICBPER ?? origen.Icbper;
        var formaPago = string.IsNullOrWhiteSpace(request.FORMA_PAGO)
            ? (string.IsNullOrWhiteSpace(origen.FormaPago) ? "Contado" : origen.FormaPago)
            : request.FORMA_PAGO!.Trim();
        var concepto = DocuConceptoNotaCreditoDefault;
        var referencia = string.IsNullOrWhiteSpace(request.NRO_DOCUMENTO_MODIFICA)
            ? $"{origen.Serie}-{origen.Numero}"
            : request.NRO_DOCUMENTO_MODIFICA!.Trim();
        var totalLetras = string.IsNullOrWhiteSpace(request.TOTAL_LETRAS)
            ? "CERO CON 00/100 SOLES"
            : request.TOTAL_LETRAS!.Trim();

        var clienteRuc = origen.ClienteRuc;
        var clienteDni = origen.ClienteDni;
        if (!string.IsNullOrWhiteSpace(request.NRO_DOCUMENTO_CLIENTE))
        {
            var tipoDocCliente = (request.TIPO_DOCUMENTO_CLIENTE ?? string.Empty).Trim();
            if (tipoDocCliente == "6")
            {
                clienteRuc = request.NRO_DOCUMENTO_CLIENTE.Trim();
                clienteDni = string.Empty;
            }
            else if (tipoDocCliente == "1")
            {
                clienteDni = request.NRO_DOCUMENTO_CLIENTE.Trim();
                clienteRuc = string.Empty;
            }
        }

        var efectivo = origen.Efectivo > 0m ? -origen.Efectivo : origen.Efectivo;
        var deposito = origen.Deposito > 0m ? -origen.Deposito : origen.Deposito;

        var cabecera = string.Join("|", new[]
        {
            origen.CompaniaId.ToString(CultureInfo.InvariantCulture),                                    // 1
            origen.NotaId.ToString(CultureInfo.InvariantCulture),                                        // 2
            "NOTA DE CREDITO",                                                                           // 3
            SanitizarCampoListaOrden(numeroNc),                                                          // 4
            origen.ClienteId.ToString(CultureInfo.InvariantCulture),                                     // 5
            fechaDocumento.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),                         // 6
            FormatearDecimalListaOrden(subTotal),                                                        // 7
            FormatearDecimalListaOrden(igv),                                                             // 8
            FormatearDecimalListaOrden(total),                                                           // 9
            SanitizarCampoListaOrden(origen.Usuario),                                                    // 10
            SanitizarCampoListaOrden(serieNc),                                                           // 11
            "07",                                                                                         // 12
            FormatearDecimalListaOrden(descuento),                                                       // 13
            origen.DocuId.ToString(CultureInfo.InvariantCulture),                                        // 14
            SanitizarCampoListaOrden(concepto),                                                          // 15
            SanitizarCampoListaOrden(hashCpe),                                                           // 16
            "ENVIADO",                                                                                    // 17
            SanitizarCampoListaOrden(totalLetras),                                                       // 18
            SanitizarCampoListaOrden(referencia),                                                        // 19
            FormatearDecimalListaOrden(icbper),                                                          // 20
            SanitizarCampoListaOrden(codSunat),                                                          // 21
            SanitizarCampoListaOrden(mensajeSunat),                                                      // 22
            FormatearDecimalListaOrden(gravada),                                                         // 23
            FormatearDecimalListaOrden(descuento),                                                       // 24
            FormatearDecimalListaOrden(efectivo),                                                        // 25
            FormatearDecimalListaOrden(deposito),                                                        // 26
            SanitizarCampoListaOrden(origen.ClienteRazon),                                               // 27
            SanitizarCampoListaOrden(clienteRuc),                                                        // 28
            SanitizarCampoListaOrden(clienteDni),                                                        // 29
            SanitizarCampoListaOrden(origen.DireccionFiscal),                                            // 30
            SanitizarCampoListaOrden(formaPago),                                                         // 31
            SanitizarCampoListaOrden(origen.EntidadBancaria),                                            // 32
            SanitizarCampoListaOrden(origen.NroOperacion)                                                // 33
        });

        var detalle = string.Join(";", origen.Detalles.Select(d => string.Join("|", new[]
        {
            FormatearDecimalListaOrden(d.Cantidad),
            SanitizarCampoListaOrden(d.Um),
            SanitizarCampoListaOrden(d.Descripcion),
            FormatearDecimalListaOrden(d.Precio),
            FormatearDecimalListaOrden(d.Importe),
            d.DetalleNotaId.ToString(CultureInfo.InvariantCulture),
            d.IdProducto.ToString(CultureInfo.InvariantCulture),
            FormatearDecimalListaOrden(d.ValorUm, 4),
            FormatearDecimalListaOrden(d.Costo, 4),
            SanitizarCampoListaOrden(d.AplicaInv)
        })));

        if (string.IsNullOrWhiteSpace(detalle))
        {
            return null;
        }

        // uspinsertarNC del script actual espera tres bloques: CABECERA[DETALLE[GUIA
        return $"{cabecera}[{detalle}[";
    }

    private async Task<NotaCreditoOrigenBd?> ObtenerOrigenNotaCreditoDesdeBdAsync(
        EnviarFacturaRequest request,
        CancellationToken cancellationToken)
    {
        var (serieRef, numeroRef) = SepararSerieNumeroComprobante(request.NRO_DOCUMENTO_MODIFICA);
        if ((!request.DOCU_ID.HasValue || request.DOCU_ID.Value <= 0) &&
            (string.IsNullOrWhiteSpace(serieRef) || string.IsNullOrWhiteSpace(numeroRef)))
        {
            return null;
        }

        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return null;
        }

        const string sql = """
            SELECT TOP (1)
                d.DocuId,
                d.TipoCodigo,
                d.DocuEstado,
                d.EstadoSunat,
                d.CompaniaId,
                d.NotaId,
                d.ClienteId,
                d.DocuEmision,
                d.DocuUsuario,
                d.DocuConcepto,
                COALESCE(n.NotaConcepto, '') AS NotaConcepto,
                d.DocuOperacion,
                d.DocuTransaccion,
                d.FormaPago,
                d.EntidadBancaria,
                d.NroOperacion,
                d.Efectivo,
                d.Deposito,
                COALESCE(n.NotaCondicion, '') AS NotaCondicion,
                COALESCE(n.NotaEstado, '') AS NotaEstado,
                d.DocuSubTotal,
                d.DocuIgv,
                d.DocuTotal,
                d.DocuSubTotal AS DocuGravada,
                CAST(0 AS decimal(18, 2)) AS DocuDescuento,
                d.ICBPER,
                COALESCE(NULLIF(LTRIM(RTRIM(w.ClienteRazon)), ''), c.ClienteRazon, '') AS ClienteRazon,
                COALESCE(NULLIF(LTRIM(RTRIM(w.ClienteRuc)), ''), c.ClienteRuc, '') AS ClienteRuc,
                COALESCE(NULLIF(LTRIM(RTRIM(w.ClienteDni)), ''), c.ClienteDni, '') AS ClienteDni,
                COALESCE(NULLIF(LTRIM(RTRIM(w.DireccionFiscal)), ''), c.ClienteDireccion, '') AS DireccionFiscal,
                d.DocuSerie,
                d.DocuNumero
            FROM DocumentoVenta d
            LEFT JOIN NotaPedido n ON n.NotaId = d.NotaId
            LEFT JOIN DocumentoVentaCpeWeb w ON w.DocuId = d.DocuId
            LEFT JOIN Cliente c ON c.ClienteId = d.ClienteId
            WHERE d.TipoCodigo IN ('01', '03')
              AND (
                    (@SerieRef <> '' AND @NumeroRef <> '' AND LTRIM(RTRIM(d.DocuSerie)) = @SerieRef AND LTRIM(RTRIM(d.DocuNumero)) = @NumeroRef)
                    OR ((@SerieRef = '' OR @NumeroRef = '') AND @DocuId > 0 AND d.DocuId = @DocuId)
                  )
            ORDER BY CASE
                        WHEN @SerieRef <> '' AND @NumeroRef <> '' AND LTRIM(RTRIM(d.DocuSerie)) = @SerieRef AND LTRIM(RTRIM(d.DocuNumero)) = @NumeroRef THEN 0
                        WHEN @DocuId > 0 AND d.DocuId = @DocuId THEN 1
                        ELSE 2
                     END,
                     d.DocuId DESC;
            """;

        await using var con = new SqlConnection(connectionString);
        await using var cmd = new SqlCommand(sql, con);
        cmd.Parameters.AddWithValue("@DocuId", request.DOCU_ID ?? 0L);
        cmd.Parameters.AddWithValue("@SerieRef", serieRef);
        cmd.Parameters.AddWithValue("@NumeroRef", numeroRef);

        await con.OpenAsync(cancellationToken);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var docuId = reader["DocuId"] == DBNull.Value ? 0L : Convert.ToInt64(reader["DocuId"]);
        var notaId = reader["NotaId"] == DBNull.Value ? 0L : Convert.ToInt64(reader["NotaId"]);
        if (docuId <= 0)
        {
            return null;
        }

        var origen = new NotaCreditoOrigenBd
        {
            DocuId = docuId,
            TipoCodigo = reader["TipoCodigo"]?.ToString()?.Trim() ?? string.Empty,
            Estado = reader["DocuEstado"]?.ToString()?.Trim() ?? string.Empty,
            EstadoSunat = reader["EstadoSunat"]?.ToString()?.Trim() ?? string.Empty,
            Condicion = reader["NotaCondicion"]?.ToString()?.Trim() ?? string.Empty,
            NotaEstado = reader["NotaEstado"]?.ToString()?.Trim() ?? string.Empty,
            CompaniaId = reader["CompaniaId"] == DBNull.Value ? 0 : Convert.ToInt32(reader["CompaniaId"]),
            NotaId = notaId,
            ClienteId = reader["ClienteId"] == DBNull.Value ? 0L : Convert.ToInt64(reader["ClienteId"]),
            Emision = reader["DocuEmision"] == DBNull.Value ? default : Convert.ToDateTime(reader["DocuEmision"], CultureInfo.InvariantCulture),
            Usuario = reader["DocuUsuario"]?.ToString()?.Trim() ?? string.Empty,
            Concepto = reader["DocuConcepto"]?.ToString()?.Trim() ?? string.Empty,
            NotaConcepto = reader["NotaConcepto"]?.ToString()?.Trim() ?? string.Empty,
            Operacion = reader["DocuOperacion"]?.ToString()?.Trim() ?? string.Empty,
            Transaccion = reader["DocuTransaccion"]?.ToString()?.Trim() ?? string.Empty,
            FormaPago = reader["FormaPago"]?.ToString()?.Trim() ?? string.Empty,
            EntidadBancaria = reader["EntidadBancaria"]?.ToString()?.Trim() ?? string.Empty,
            NroOperacion = reader["NroOperacion"]?.ToString()?.Trim() ?? string.Empty,
            Efectivo = reader["Efectivo"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["Efectivo"]),
            Deposito = reader["Deposito"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["Deposito"]),
            SubTotal = reader["DocuSubTotal"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuSubTotal"]),
            Igv = reader["DocuIgv"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuIgv"]),
            Total = reader["DocuTotal"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuTotal"]),
            Gravada = reader["DocuGravada"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuGravada"]),
            Descuento = reader["DocuDescuento"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DocuDescuento"]),
            Icbper = reader["ICBPER"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["ICBPER"]),
            ClienteRazon = reader["ClienteRazon"]?.ToString()?.Trim() ?? string.Empty,
            ClienteRuc = reader["ClienteRuc"]?.ToString()?.Trim() ?? string.Empty,
            ClienteDni = reader["ClienteDni"]?.ToString()?.Trim() ?? string.Empty,
            DireccionFiscal = reader["DireccionFiscal"]?.ToString()?.Trim() ?? string.Empty,
            Serie = reader["DocuSerie"]?.ToString()?.Trim() ?? string.Empty,
            Numero = reader["DocuNumero"]?.ToString()?.Trim() ?? string.Empty
        };

        origen.Detalles = (await ObtenerDetallesOrigenNotaCreditoDesdeBdAsync(origen.DocuId, cancellationToken)).ToList();
        return origen.Detalles.Count == 0 ? null : origen;
    }

    private async Task<IReadOnlyList<NotaCreditoOrigenDetalleBd>> ObtenerDetallesOrigenNotaCreditoDesdeBdAsync(
        long docuIdOrigen,
        CancellationToken cancellationToken)
    {
        var connectionString = _configuration.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString) || docuIdOrigen <= 0)
        {
            return Array.Empty<NotaCreditoOrigenDetalleBd>();
        }

        const string sql = """
            SELECT
                dd.IdProducto,
                dd.DetalleCantidad,
                dd.DetalleUM,
                COALESCE(p.ProductoNombre, '') AS Descripcion,
                dd.DetallPrecio,
                dd.DetalleImporte,
                COALESCE(dd.DetalleNotaId, dp.DetalleId, 0) AS DetalleNotaId,
                COALESCE(dd.ValorUM, dp.ValorUM, 1) AS ValorUM,
                COALESCE(dp.DetalleCosto, p.ProductoCosto, 0) AS Costo,
                COALESCE(NULLIF(p.ProductoINV, ''), 'S') AS AplicaINV,
                COALESCE(NULLIF(s.CodigoSunat, ''), '') AS CodigoSunat
            FROM DetalleDocumento dd
            LEFT JOIN DetallePedido dp
                ON dp.DetalleId = dd.DetalleNotaId
            LEFT JOIN Producto p
                ON p.IdProducto = dd.IdProducto
            LEFT JOIN Sublinea s
                ON s.IdSubLinea = p.IdSubLinea
            WHERE dd.DocuId = @DocuId
            ORDER BY dd.DetalleId ASC;
            """;

        await using var con = new SqlConnection(connectionString);
        await using var cmd = new SqlCommand(sql, con);
        cmd.Parameters.AddWithValue("@DocuId", docuIdOrigen);

        await con.OpenAsync(cancellationToken);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        var lista = new List<NotaCreditoOrigenDetalleBd>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var idProducto = reader["IdProducto"] == DBNull.Value ? 0L : Convert.ToInt64(reader["IdProducto"]);
            if (idProducto <= 0)
            {
                continue;
            }

            var aplicaInvRaw = reader["AplicaINV"]?.ToString()?.Trim().ToUpperInvariant();
            var aplicaInv = aplicaInvRaw == "N" ? "N" : "S";

            lista.Add(new NotaCreditoOrigenDetalleBd
            {
                IdProducto = idProducto,
                Cantidad = reader["DetalleCantidad"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DetalleCantidad"]),
                Um = reader["DetalleUM"]?.ToString()?.Trim() ?? string.Empty,
                Descripcion = reader["Descripcion"]?.ToString()?.Trim() ?? string.Empty,
                Precio = reader["DetallPrecio"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DetallPrecio"]),
                Importe = reader["DetalleImporte"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["DetalleImporte"]),
                DetalleNotaId = reader["DetalleNotaId"] == DBNull.Value ? 0L : Convert.ToInt64(reader["DetalleNotaId"]),
                ValorUm = reader["ValorUM"] == DBNull.Value ? 1m : Convert.ToDecimal(reader["ValorUM"]),
                Costo = reader["Costo"] == DBNull.Value ? 0m : Convert.ToDecimal(reader["Costo"]),
                AplicaInv = aplicaInv,
                CodigoSunat = reader["CodigoSunat"]?.ToString()?.Trim() ?? string.Empty
            });
        }

        return lista;
    }

    private static (string Serie, string Numero) SepararSerieNumeroComprobante(string? nroComprobante)
    {
        var valor = (nroComprobante ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(valor))
        {
            return (string.Empty, string.Empty);
        }

        var pos = valor.IndexOf('-', StringComparison.Ordinal);
        if (pos <= 0 || pos >= valor.Length - 1)
        {
            return (string.Empty, valor);
        }

        return (valor[..pos].Trim(), valor[(pos + 1)..].Trim());
    }

    private static string SanitizarCampoListaOrden(string? valor)
    {
        if (string.IsNullOrWhiteSpace(valor))
        {
            return string.Empty;
        }

        return valor
            .Trim()
            .Replace("|", " ", StringComparison.Ordinal)
            .Replace("[", "(", StringComparison.Ordinal)
            .Replace("]", ")", StringComparison.Ordinal)
            .Replace(";", ",", StringComparison.Ordinal);
    }

    private static string ForzarDocuConceptoListaOrdenNotaCredito(string listaOrdenNc)
    {
        if (string.IsNullOrWhiteSpace(listaOrdenNc))
        {
            return listaOrdenNc;
        }

        var posSeparadorCabecera = listaOrdenNc.IndexOf('[', StringComparison.Ordinal);
        if (posSeparadorCabecera <= 0)
        {
            return listaOrdenNc;
        }

        var cabecera = listaOrdenNc[..posSeparadorCabecera];
        var resto = listaOrdenNc[posSeparadorCabecera..];
        var campos = cabecera.Split('|');
        if (campos.Length < 15)
        {
            return listaOrdenNc;
        }

        campos[14] = SanitizarCampoListaOrden(DocuConceptoNotaCreditoDefault);
        return string.Join("|", campos) + resto;
    }

    private static bool RangoResumenContieneBoleta(string? rangoNumero, string serieBoleta, string numeroBoleta)
    {
        var serie = (serieBoleta ?? string.Empty).Trim().ToUpperInvariant();
        var numero = (numeroBoleta ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(serie) || string.IsNullOrWhiteSpace(numero))
        {
            return false;
        }

        var rango = (rangoNumero ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(rango))
        {
            return false;
        }

        var comprobante = $"{serie}-{numero}";
        if (string.Equals(rango, comprobante, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (rango.Contains(comprobante, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var partes = rango.Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (partes.Length != 4)
        {
            return false;
        }

        var serieInicio = partes[0].Trim().ToUpperInvariant();
        var numeroInicio = partes[1].Trim();
        var serieFin = partes[2].Trim().ToUpperInvariant();
        var numeroFin = partes[3].Trim();

        if (!string.Equals(serieInicio, serie, StringComparison.Ordinal) ||
            !string.Equals(serieFin, serie, StringComparison.Ordinal))
        {
            return false;
        }

        if (!int.TryParse(numeroInicio, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ini) ||
            !int.TryParse(numeroFin, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fin) ||
            !int.TryParse(numero, NumberStyles.Integer, CultureInfo.InvariantCulture, out var actual))
        {
            return false;
        }

        if (ini > fin)
        {
            (ini, fin) = (fin, ini);
        }

        return actual >= ini && actual <= fin;
    }

    private static string ResolverUsuarioRegistroResumen(
        EnviarResumenBoletasRequest request,
        string? usuarioDocumento,
        ClaimsPrincipal? principal)
    {
        if (!string.IsNullOrWhiteSpace(request.USUARIO))
        {
            return request.USUARIO.Trim();
        }

        if (!string.IsNullOrWhiteSpace(usuarioDocumento))
        {
            return usuarioDocumento.Trim();
        }

        var usuarioClaim = ObtenerUsuarioDesdeClaims(principal);
        if (!string.IsNullOrWhiteSpace(usuarioClaim))
        {
            return usuarioClaim.Trim();
        }

        if (!string.IsNullOrWhiteSpace(request.USUARIO_SOL_EMPRESA))
        {
            return request.USUARIO_SOL_EMPRESA.Trim();
        }

        return "SYSTEM";
    }

    private static string? ObtenerUsuarioDesdeClaims(ClaimsPrincipal? principal)
    {
        if (principal is null)
        {
            return null;
        }

        var tipos = new[]
        {
            ClaimTypes.NameIdentifier,
            ClaimTypes.Name,
            "nameid",
            "unique_name",
            "preferred_username",
            "username",
            "usuario",
            "Usuario",
            "user"
        };

        foreach (var tipo in tipos)
        {
            var valor = principal.Claims
                .FirstOrDefault(c => string.Equals(c.Type, tipo, StringComparison.OrdinalIgnoreCase))
                ?.Value;
            if (!string.IsNullOrWhiteSpace(valor))
            {
                return valor.Trim();
            }
        }

        return null;
    }

    private static string ObtenerValorLegacy(Dictionary<string, string>? data, string key, string fallback = "")
    {
        if (data is null)
        {
            return fallback;
        }

        return data.TryGetValue(key, out var valor) ? valor ?? fallback : fallback;
    }

    private static int? ParseTipoProceso(JsonElement tipoProceso)
    {
        if (tipoProceso.ValueKind == JsonValueKind.Number && tipoProceso.TryGetInt32(out var tipoProcesoNumerico))
        {
            return tipoProcesoNumerico;
        }

        if (tipoProceso.ValueKind == JsonValueKind.String &&
            int.TryParse(tipoProceso.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tipoProcesoTexto))
        {
            return tipoProcesoTexto;
        }

        return null;
    }

    private static bool EsFechaIsoValida(string? valor)
    {
        if (string.IsNullOrWhiteSpace(valor))
        {
            return false;
        }

        return DateTime.TryParseExact(
            valor.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out _);
    }

    private static void AgregarErrorSiVacio(List<string> errores, string? valor, string mensaje)
    {
        if (string.IsNullOrWhiteSpace(valor))
        {
            errores.Add(mensaje);
        }
    }

    private static string ResolverRutaPfx(string rutaPfx)
    {
        var valor = (rutaPfx ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(valor))
        {
            return valor;
        }

        if (!TryObtenerBytesDesdeBase64(valor, out var bytesPfx))
        {
            return ResolverRutaPfxDesdeArchivoOCarpeta(valor);
        }

        var directorioCertificados = ObtenerDirectorioCertificados();
        Directory.CreateDirectory(directorioCertificados);
        var fileName = $"cert_{DateTime.UtcNow:yyyyMMddHHmmssfff}_{Guid.NewGuid():N}.pfx";
        var rutaCompleta = Path.Combine(directorioCertificados, fileName);
        System.IO.File.WriteAllBytes(rutaCompleta, bytesPfx);
        return rutaCompleta;
    }

    private static string ResolverRutaPfxDesdeArchivoOCarpeta(string valor)
    {
        if (System.IO.File.Exists(valor))
        {
            return valor;
        }

        if (Directory.Exists(valor))
        {
            var certificado = BuscarCertificadoEnDirectorio(valor);
            return string.IsNullOrWhiteSpace(certificado) ? valor : certificado;
        }

        if (Path.IsPathRooted(valor))
        {
            return valor;
        }

        var candidato = Path.Combine(ObtenerDirectorioCertificados(), valor);
        if (System.IO.File.Exists(candidato))
        {
            return candidato;
        }

        if (Directory.Exists(candidato))
        {
            var certificado = BuscarCertificadoEnDirectorio(candidato);
            return string.IsNullOrWhiteSpace(certificado) ? candidato : certificado;
        }

        return valor;
    }

    private static Dictionary<string, string>? CrearRespuestaCertificadoInvalidoSiCorresponde(string? rutaOriginal, string rutaNormalizada)
    {
        if (System.IO.File.Exists(rutaNormalizada))
        {
            return null;
        }

        var original = string.IsNullOrWhiteSpace(rutaOriginal) ? "(vacío)" : rutaOriginal.Trim();
        var mensaje = $"No se pudo encontrar el certificado PFX/P12 desde '{original}'. Ruta resuelta: '{rutaNormalizada}'. Verifica la configuración CPE de la compañía y que el archivo exista en la carpeta CPE del servidor.";

        return new Dictionary<string, string>
        {
            ["flg_rta"] = "0",
            ["mensaje"] = mensaje,
            ["cod_sunat"] = string.Empty,
            ["msj_sunat"] = mensaje,
            ["hash_cpe"] = string.Empty,
            ["hash_cdr"] = string.Empty,
            ["cdr_base64"] = string.Empty
        };
    }

    private static string BuscarCertificadoEnDirectorio(string directorio)
    {
        try
        {
            return Directory
                .EnumerateFiles(directorio, "*.*", SearchOption.AllDirectories)
                .FirstOrDefault(path =>
                    path.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) ||
                    path.EndsWith(".p12", StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static bool TryObtenerBytesDesdeBase64(string valor, out byte[] bytes)
    {
        bytes = Array.Empty<byte>();
        var candidato = valor.Trim();

        const string marcadorBase64 = "base64,";
        var indiceMarcador = candidato.IndexOf(marcadorBase64, StringComparison.OrdinalIgnoreCase);
        if (candidato.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && indiceMarcador >= 0)
        {
            candidato = candidato[(indiceMarcador + marcadorBase64.Length)..];
        }

        candidato = candidato.Replace("\r", string.Empty).Replace("\n", string.Empty).Trim();

        if (candidato.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase) ||
            candidato.EndsWith(".p12", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (candidato.Length < 128 || !EsCadenaBase64(candidato))
        {
            return false;
        }

        try
        {
            if (candidato.Length % 4 != 0)
            {
                candidato = candidato.PadRight(candidato.Length + (4 - (candidato.Length % 4)), '=');
            }

            bytes = Convert.FromBase64String(candidato);
            return bytes.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool EsCadenaBase64(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if ((ch >= 'A' && ch <= 'Z') ||
                (ch >= 'a' && ch <= 'z') ||
                (ch >= '0' && ch <= '9') ||
                ch == '+' || ch == '/' || ch == '=')
            {
                continue;
            }
            return false;
        }
        return true;
    }

    private static object NormalizarUrlDocumento(string? url)
    {
        var valor = url?.Trim();
        return string.IsNullOrWhiteSpace(valor) ? DBNull.Value : valor;
    }

    private static string? NormalizarUrlDocumentoTexto(string? url)
    {
        var valor = url?.Trim();
        return string.IsNullOrWhiteSpace(valor) ? null : valor;
    }

    private static DateTime? ObtenerFechaVencimientoDocumento(EnviarFacturaRequest request, DateTime fechaEmision)
    {
        return DateTime.TryParseExact(
            request.FECHA_VTO?.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var fechaPago)
            ? fechaPago.Date
            : fechaEmision.Date;
    }

    private static string? FormatearFechaReader(IDataRecord reader, string campo)
    {
        return reader[campo] == DBNull.Value
            ? null
            : Convert.ToDateTime(reader[campo], CultureInfo.InvariantCulture).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static async Task ActualizarDocuFechaPagoSiExisteAsync(
        SqlConnection con,
        SqlTransaction tx,
        long docuId,
        DateTime? fechaPago,
        CancellationToken cancellationToken)
    {
        if (docuId <= 0 || !fechaPago.HasValue)
        {
            return;
        }

        await GuardarDocumentoVentaCpeWebAsync(
            con,
            tx,
            docuId,
            fechaPago: fechaPago.Value.Date,
            cancellationToken: cancellationToken);
    }

    private static async Task GuardarDocumentoVentaCpeWebAsync(
        SqlConnection con,
        SqlTransaction tx,
        long docuId,
        string? clienteRazon = null,
        string? clienteRuc = null,
        string? clienteDni = null,
        string? direccionFiscal = null,
        string? docuPdfUrl = null,
        string? docuXmlUrl = null,
        string? docuCdrUrl = null,
        DateTime? fechaPago = null,
        CancellationToken cancellationToken = default)
    {
        if (docuId <= 0)
        {
            return;
        }

        const string sql = """
            UPDATE DocumentoVentaCpeWeb
            SET ClienteRazon = CASE WHEN @ClienteRazon IS NULL THEN ClienteRazon ELSE @ClienteRazon END,
                ClienteRuc = CASE WHEN @ClienteRuc IS NULL THEN ClienteRuc ELSE @ClienteRuc END,
                ClienteDni = CASE WHEN @ClienteDni IS NULL THEN ClienteDni ELSE @ClienteDni END,
                DireccionFiscal = CASE WHEN @DireccionFiscal IS NULL THEN DireccionFiscal ELSE @DireccionFiscal END,
                DocuPdfUrl = CASE WHEN @DocuPdfUrl IS NULL THEN DocuPdfUrl ELSE @DocuPdfUrl END,
                DocuXmlUrl = CASE WHEN @DocuXmlUrl IS NULL THEN DocuXmlUrl ELSE @DocuXmlUrl END,
                DocuCdrUrl = CASE WHEN @DocuCdrUrl IS NULL THEN DocuCdrUrl ELSE @DocuCdrUrl END,
                DocuFechaPago = CASE WHEN @DocuFechaPago IS NULL THEN DocuFechaPago ELSE @DocuFechaPago END
            WHERE DocuId = @DocuId;

            IF @@ROWCOUNT = 0
            BEGIN
                INSERT INTO DocumentoVentaCpeWeb
                (
                    DocuId, ClienteRazon, ClienteRuc, ClienteDni, DireccionFiscal,
                    DocuPdfUrl, DocuXmlUrl, DocuCdrUrl, DocuFechaPago
                )
                VALUES
                (
                    @DocuId, @ClienteRazon, @ClienteRuc, @ClienteDni, @DireccionFiscal,
                    @DocuPdfUrl, @DocuXmlUrl, @DocuCdrUrl, @DocuFechaPago
                );
            END
            """;

        await using var cmd = new SqlCommand(sql, con, tx);
        cmd.Parameters.AddWithValue("@DocuId", docuId);
        cmd.Parameters.AddWithValue("@ClienteRazon", string.IsNullOrWhiteSpace(clienteRazon) ? DBNull.Value : clienteRazon.Trim());
        cmd.Parameters.AddWithValue("@ClienteRuc", string.IsNullOrWhiteSpace(clienteRuc) ? DBNull.Value : clienteRuc.Trim());
        cmd.Parameters.AddWithValue("@ClienteDni", string.IsNullOrWhiteSpace(clienteDni) ? DBNull.Value : clienteDni.Trim());
        cmd.Parameters.AddWithValue("@DireccionFiscal", string.IsNullOrWhiteSpace(direccionFiscal) ? DBNull.Value : direccionFiscal.Trim());
        cmd.Parameters.AddWithValue("@DocuPdfUrl", string.IsNullOrWhiteSpace(docuPdfUrl) ? DBNull.Value : docuPdfUrl.Trim());
        cmd.Parameters.AddWithValue("@DocuXmlUrl", string.IsNullOrWhiteSpace(docuXmlUrl) ? DBNull.Value : docuXmlUrl.Trim());
        cmd.Parameters.AddWithValue("@DocuCdrUrl", string.IsNullOrWhiteSpace(docuCdrUrl) ? DBNull.Value : docuCdrUrl.Trim());
        cmd.Parameters.AddWithValue("@DocuFechaPago", fechaPago.HasValue ? fechaPago.Value.Date : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string ObtenerDirectorioCertificados()
    {
        var configurado = Environment.GetEnvironmentVariable("CPE_PFX_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(configurado))
        {
            return configurado.Trim();
        }

        var preferido = @"D:\CPE\FIRMABETA";
        try
        {
            Directory.CreateDirectory(preferido);
            return preferido;
        }
        catch
        {
            var fallback = Path.Combine(AppContext.BaseDirectory, "legacy-cpe", "FIRMABETA");
            Directory.CreateDirectory(fallback);
            return fallback;
        }
    }

    private sealed class TributacionDocumento
    {
        public decimal Total { get; set; }
        public decimal SubTotal { get; set; }
        public decimal Igv { get; set; }
        public decimal Gravada { get; set; }
    }

    private sealed class ClienteDocumentoInfo
    {
        public string ClienteRazon { get; set; } = string.Empty;
        public string ClienteRuc { get; set; } = string.Empty;
        public string ClienteDni { get; set; } = string.Empty;
        public string DireccionFiscal { get; set; } = string.Empty;
    }

    private sealed class NotaCreditoOrigenBd
    {
        public long DocuId { get; set; }
        public string TipoCodigo { get; set; } = string.Empty;
        public string Estado { get; set; } = string.Empty;
        public string EstadoSunat { get; set; } = string.Empty;
        public string Condicion { get; set; } = string.Empty;
        public string NotaEstado { get; set; } = string.Empty;
        public int CompaniaId { get; set; }
        public long NotaId { get; set; }
        public long ClienteId { get; set; }
        public DateTime Emision { get; set; }
        public string Usuario { get; set; } = string.Empty;
        public string Concepto { get; set; } = string.Empty;
        public string NotaConcepto { get; set; } = string.Empty;
        public string Operacion { get; set; } = string.Empty;
        public string Transaccion { get; set; } = string.Empty;
        public string FormaPago { get; set; } = string.Empty;
        public string EntidadBancaria { get; set; } = string.Empty;
        public string NroOperacion { get; set; } = string.Empty;
        public decimal Efectivo { get; set; }
        public decimal Deposito { get; set; }
        public decimal SubTotal { get; set; }
        public decimal Igv { get; set; }
        public decimal Total { get; set; }
        public decimal Gravada { get; set; }
        public decimal Descuento { get; set; }
        public decimal Icbper { get; set; }
        public string ClienteRazon { get; set; } = string.Empty;
        public string ClienteRuc { get; set; } = string.Empty;
        public string ClienteDni { get; set; } = string.Empty;
        public string DireccionFiscal { get; set; } = string.Empty;
        public string Serie { get; set; } = string.Empty;
        public string Numero { get; set; } = string.Empty;
        public List<NotaCreditoOrigenDetalleBd> Detalles { get; set; } = new();
    }

    private sealed class NotaCreditoOrigenDetalleBd
    {
        public long IdProducto { get; set; }
        public decimal Cantidad { get; set; }
        public string Um { get; set; } = string.Empty;
        public string Descripcion { get; set; } = string.Empty;
        public decimal Precio { get; set; }
        public decimal Importe { get; set; }
        public long DetalleNotaId { get; set; }
        public decimal ValorUm { get; set; }
        public decimal Costo { get; set; }
        public string AplicaInv { get; set; } = "S";
        public string CodigoSunat { get; set; } = string.Empty;
    }

    private static IReadOnlyList<PagoVariosItemResponse> ParsePagoVariosItems(string raw)
    {
        var rows = (raw ?? string.Empty).Split('¬').Skip(3);
        var items = new List<PagoVariosItemResponse>();

        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row) || row.TrimStart().StartsWith("~", StringComparison.Ordinal))
                break;

            var values = row.Split('|');
            static string Get(string[] values, int index)
                => index >= 0 && index < values.Length ? values[index].Trim() : string.Empty;

            if (!long.TryParse(Get(values, 0), NumberStyles.Any, CultureInfo.InvariantCulture, out var docuId))
                continue;
            if (!long.TryParse(Get(values, 1), NumberStyles.Any, CultureInfo.InvariantCulture, out var notaId))
                continue;

            decimal.TryParse(Get(values, 5), NumberStyles.Number, CultureInfo.GetCultureInfo("en-US"), out var monto);
            items.Add(new PagoVariosItemResponse
            {
                DocuId = docuId,
                NotaId = notaId,
                Documento = Get(values, 2),
                Codigo = Get(values, 3),
                RazonSocial = Get(values, 4),
                Monto = monto,
                ConceptoOBS = Get(values, 7)
            });
        }

        return items;
    }

    private sealed record UbigeoInfo(string Codigo, string Departamento, string Provincia, string Distrito);

    private static bool TryObtenerRangoDesdeData(string data, out DateTime fechaInicio, out DateTime fechaFin, out string? error)
    {
        fechaInicio = default;
        fechaFin = default;
        error = null;

        var partes = data.Split('|');
        if (partes.Length == 0 || string.IsNullOrWhiteSpace(partes[0]))
        {
            error = "Data inválido. Formato esperado: MM/dd/yyyy|MM/dd/yyyy.";
            return false;
        }

        var formatos = new[] { "MM/dd/yyyy", "M/d/yyyy", "dd/MM/yyyy", "d/M/yyyy", "yyyy-MM-dd", "yyyy/MM/dd" };
        if (!DateTime.TryParseExact(
                partes[0].Trim(),
                formatos,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var fechaInicioTmp)
            && !DateTime.TryParse(partes[0].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out fechaInicioTmp))
        {
            error = "No se pudo interpretar la fecha inicial en Data.";
            return false;
        }

        var fechaFinTmp = fechaInicioTmp;
        if (partes.Length > 1 && !string.IsNullOrWhiteSpace(partes[1]))
        {
            if (!DateTime.TryParseExact(
                    partes[1].Trim(),
                    formatos,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out fechaFinTmp)
                && !DateTime.TryParse(partes[1].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out fechaFinTmp))
            {
                error = "No se pudo interpretar la fecha final en Data.";
                return false;
            }
        }

        if (fechaInicioTmp.Date > fechaFinTmp.Date)
        {
            error = "La fecha inicial no puede ser mayor que la fecha final.";
            return false;
        }

        fechaInicio = fechaInicioTmp.Date;
        fechaFin = fechaFinTmp.Date;
        return true;
    }
}

public class EnviarFacturaRequest
{
    public string? MachineName { get; set; }
    public long? NOTA_ID { get; set; }
    public long? DOCU_ID { get; set; }
    public int? COMPANIA_ID { get; set; }
    public long? CLIENTE_ID { get; set; }
    public string? USUARIO { get; set; }
    public string? COD_SUNAT { get; set; }
    public string? MSJ_SUNAT { get; set; }
    public string? HASH_CPE { get; set; }
    public string? HASH_CDR { get; set; }
    public string? DOCU_PDF_URL { get; set; }
    public string? DOCU_XML_URL { get; set; }
    public string? DOCU_CDR_URL { get; set; }
    public string? PdfUrl { get; set; }
    public string? XmlUrl { get; set; }
    public string? CdrUrl { get; set; }
    public string? ErrorArchivosCpe { get; set; }
    public string? TIPO_OPERACION { get; set; }
    public string? HORA_REGISTRO { get; set; }
    public decimal? TOTAL_GRAVADAS { get; set; }
    public decimal? TOTAL_INAFECTA { get; set; }
    public decimal? TOTAL_EXONERADAS { get; set; }
    public decimal? TOTAL_GRATUITAS { get; set; }
    public decimal? TOTAL_DESCUENTO { get; set; }
    public decimal? SUB_TOTAL { get; set; }
    public decimal? POR_IGV { get; set; }
    public decimal? TOTAL_IGV { get; set; }
    public decimal? TOTAL_ISC { get; set; }
    public decimal? TOTAL_EXPORTACION { get; set; }
    public decimal? TOTAL_OTR_IMP { get; set; }
    public decimal? TOTAL_ICBPER { get; set; }
    public decimal? TOTAL { get; set; }
    public string? TOTAL_LETRAS { get; set; }
    public string? NRO_GUIA_REMISION { get; set; }
    public string? FECHA_GUIA_REMISION { get; set; }
    public string? COD_GUIA_REMISION { get; set; }
    public string? NRO_OTR_COMPROBANTE { get; set; }
    public string? COD_OTR_COMPROBANTE { get; set; }
    public string? TIPO_COMPROBANTE_MODIFICA { get; set; }
    public string? NRO_DOCUMENTO_MODIFICA { get; set; }
    public string? COD_TIPO_MOTIVO { get; set; }
    public string? DESCRIPCION_MOTIVO { get; set; }
    public string? NRO_COMPROBANTE { get; set; }
    public string? FECHA_DOCUMENTO { get; set; }
    public string? COD_TIPO_DOCUMENTO { get; set; }
    public string? COD_MONEDA { get; set; }
    public string? NRO_DOCUMENTO_CLIENTE { get; set; }
    public string? RAZON_SOCIAL_CLIENTE { get; set; }
    public string? TIPO_DOCUMENTO_CLIENTE { get; set; }
    public string? DIRECCION_CLIENTE { get; set; }
    public string? CIUDAD_CLIENTE { get; set; }
    public string? COD_PAIS_CLIENTE { get; set; }
    public string? COD_UBIGEO_CLIENTE { get; set; }
    public string? DEPARTAMENTO_CLIENTE { get; set; }
    public string? PROVINCIA_CLIENTE { get; set; }
    public string? DISTRITO_CLIENTE { get; set; }
    public string? NRO_DOCUMENTO_EMPRESA { get; set; }
    public string? TIPO_DOCUMENTO_EMPRESA { get; set; }
    public string? NOMBRE_COMERCIAL_EMPRESA { get; set; }
    public string? CODIGO_UBIGEO_EMPRESA { get; set; }
    public string? DIRECCION_EMPRESA { get; set; }
    public string? CONTACTO_EMPRESA { get; set; }
    public string? DEPARTAMENTO_EMPRESA { get; set; }
    public string? PROVINCIA_EMPRESA { get; set; }
    public string? DISTRITO_EMPRESA { get; set; }
    public string? CODIGO_PAIS_EMPRESA { get; set; }
    public string? RAZON_SOCIAL_EMPRESA { get; set; }
    public string? USUARIO_SOL_EMPRESA { get; set; }
    public string? PASS_SOL_EMPRESA { get; set; }
    public string? CONTRA_FIRMA { get; set; }
    public JsonElement TIPO_PROCESO { get; set; }
    public string? FECHA_VTO { get; set; }
    public string? FORMA_PAGO { get; set; }
    public string? GLOSA { get; set; }
    public string? RUTA_PFX { get; set; }
    public string? CODIGO_ANEXO { get; set; }
    public string? CUENTA_DETRACCION { get; set; }
    public decimal? MONTO_DETRACCION { get; set; }
    public decimal? PORCENTAJE_DES { get; set; }
    public string? LISTA_ORDEN_NC { get; set; }
    public List<EnviarFacturaDetalleRequest> detalle { get; set; } = new();
}

public class ActualizarArchivosFacturaServicioRequest
{
    public string? DOCU_PDF_URL { get; set; }
    public string? DOCU_XML_URL { get; set; }
    public string? DOCU_CDR_URL { get; set; }
    public string? PdfUrl { get; set; }
    public string? XmlUrl { get; set; }
    public string? CdrUrl { get; set; }
}

public class EnviarFacturaDetalleRequest
{
    public int? item { get; set; }
    public string? unidadMedida { get; set; }
    public decimal? cantidad { get; set; }
    public decimal? precio { get; set; }
    public decimal? importe { get; set; }
    public double? impuestoIcbper { get; set; }
    public int? cantidadBolsas { get; set; }
    public double? sunatIcbper { get; set; }
    public string? precioTipoCodigo { get; set; }
    public decimal? igv { get; set; }
    public decimal? biIsc { get; set; }
    public decimal? porIsc { get; set; }
    public string? tipoIsc { get; set; }
    public decimal? isc { get; set; }
    public string? codTipoOperacion { get; set; }
    public string? codigo { get; set; }
    public string? codigoSunat { get; set; }
    public string? descripcion { get; set; }
    public decimal? descuento { get; set; }
    public decimal? subTotal { get; set; }
    public decimal? precioSinImpuesto { get; set; }
}

public class NotaPedidoConDetalleRequest
{
    public NotaPedido? Nota { get; set; }
    public List<DetalleNota>? Detalles { get; set; }
    public string? MachineName { get; set; }
    public decimal? TotalObsOriginal { get; set; }
}

public class AnularDocumentoRequest
{
    public string? ListaOrden { get; set; }
    public string? Data { get; set; }
}

public class AnularBoletaIndividualRequest
{
    public string? MachineName { get; set; }
    public long? DOCU_ID { get; set; }
    public string? NRO_DOCUMENTO_MODIFICA { get; set; }
    public string? NRO_COMPROBANTE { get; set; }
    public string? HASH_CPE { get; set; }
    public string? MSJ_SUNAT { get; set; }
    public string? TICKET_REFERENCIA { get; set; }
    public string? DESCRIPCION_MOTIVO { get; set; }
    public string? FECHA_DOCUMENTO { get; set; }
}

public class ListaDocumentosRequest
{
    public string Data { get; set; } = string.Empty;
}

public class PagoVariosItemResponse
{
    public long DocuId { get; set; }
    public long NotaId { get; set; }
    public string Documento { get; set; } = string.Empty;
    public string Codigo { get; set; } = string.Empty;
    public string RazonSocial { get; set; } = string.Empty;
    public decimal Monto { get; set; }
    public string ConceptoOBS { get; set; } = string.Empty;
}

public class PagoVariosHistorialItemResponse
{
    public long PagoId { get; set; }
    public long CajaId { get; set; }
    public string FechaEmision { get; set; } = string.Empty;
    public string Descripcion { get; set; } = string.Empty;
    public string FormaPago { get; set; } = string.Empty;
    public string Entidad { get; set; } = string.Empty;
    public decimal Efectivo { get; set; }
    public decimal Deposito { get; set; }
    public string NroOperacion { get; set; } = string.Empty;
    public string Usuario { get; set; } = string.Empty;
    public decimal Total { get; set; }
}

public class PagoVariosDetalleItemResponse
{
    public long DocuId { get; set; }
    public long NotaId { get; set; }
    public string Documento { get; set; } = string.Empty;
    public string Codigo { get; set; } = string.Empty;
    public string RazonSocial { get; set; } = string.Empty;
    public decimal Monto { get; set; }
    public string ConceptoOBS { get; set; } = string.Empty;
    public decimal Efectivo { get; set; }
    public decimal Deposito { get; set; }
}

public class EliminarPagoVariosRequest
{
    public string? Clave { get; set; }
}

public class EliminarNotaPedidoRequest
{
    public string? Clave { get; set; }
}

public class RegistrarPagoVariosRequest
{
    public int UsuarioId { get; set; }
    public string? Usuario { get; set; }
    public string? FormaPago { get; set; }
    public string? Entidad { get; set; }
    public decimal Efectivo { get; set; }
    public decimal Deposito { get; set; }
    public string? NroOperacion { get; set; }
    public string? Descripcion { get; set; }
    public string? ConceptoOBS { get; set; }
    public string? Image { get; set; }
    public List<RegistrarPagoVariosDetalleRequest> Detalles { get; set; } = new();
}

public class RegistrarPagoVariosDetalleRequest
{
    public long DocuId { get; set; }
    public long NotaId { get; set; }
    public decimal Monto { get; set; }
    public string? ConceptoOBS { get; set; }
}

public class ListaBajasRequest
{
    public string Data { get; set; } = string.Empty;
}

public class RegistrarResumenBoletasRequest
{
    public string? ListaOrden { get; set; }
    public string? Data { get; set; }
}

public class LdDocumentosLegacyRequest
{
    public string Data { get; set; } = string.Empty;
}

public class ConsultarResumenTicketRequest
{
    public long? RESUMEN_ID { get; set; }
    public int? COMPANIA_ID { get; set; }
    public string? TICKET { get; set; }
    public string? CODIGO_SUNAT { get; set; }
    public string? MENSAJE_SUNAT { get; set; }
    public string? ESTADO { get; set; }
    public string? SECUENCIA { get; set; }
    public string? RUC { get; set; }
    public string? USUARIO_SOL_EMPRESA { get; set; }
    public string? PASS_SOL_EMPRESA { get; set; }
    public string? TIPO_DOCUMENTO { get; set; }
    public JsonElement TIPO_PROCESO { get; set; }
    public int? INTENTOS { get; set; }
}

public class GuardarCredencialesSunatRequest
{
    public int CompaniaId { get; set; }
    public string UsuarioSOL { get; set; } = string.Empty;
    public string ClaveSOL { get; set; } = string.Empty;
    public IFormFile? Certificado { get; set; }
    public string ClaveCertificado { get; set; } = string.Empty;
    public int Entorno { get; set; }
}

public class EnviarResumenBoletasRequest
{
    public string? NRO_DOCUMENTO_EMPRESA { get; set; }
    public string? RAZON_SOCIAL { get; set; }
    public string? TIPO_DOCUMENTO { get; set; }
    public string? CODIGO { get; set; }
    public string? SERIE { get; set; }
    public string? SECUENCIA { get; set; }
    public string? FECHA_REFERENCIA { get; set; }
    public string? FECHA_DOCUMENTO { get; set; }
    public JsonElement TIPO_PROCESO { get; set; }
    public string? CONTRA_FIRMA { get; set; }
    public string? USUARIO_SOL_EMPRESA { get; set; }
    public string? USUARIO { get; set; }
    public string? PASS_SOL_EMPRESA { get; set; }
    public string? RUTA_PFX { get; set; }
    public int? COMPANIA_ID { get; set; }
    public string? RANGO_NUMEROS { get; set; }
    public decimal? SUBTOTAL { get; set; }
    public decimal? IGV { get; set; }
    public decimal? ICBPER { get; set; }
    public decimal? TOTAL { get; set; }
    public int? STATUS { get; set; }
    public List<EnviarResumenBoletasDetalleRequest> detalle { get; set; } = new();
}

public class EnviarResumenBoletasDetalleRequest
{
    public int? item { get; set; }
    public string? tipoComprobante { get; set; }
    public string? nroComprobante { get; set; }
    public string? serie { get; set; }
    public string? numero { get; set; }
    public string? descripcion { get; set; }
    public string? tipoDocumento { get; set; }
    public string? nroDocumento { get; set; }
    public string? tipoComprobanteRef { get; set; }
    public string? nroComprobanteRef { get; set; }
    public string? statu { get; set; }
    public string? codMoneda { get; set; }
    public decimal? total { get; set; }
    public decimal? icbper { get; set; }
    public decimal? gravada { get; set; }
    public decimal? isc { get; set; }
    public decimal? igv { get; set; }
    public decimal? otros { get; set; }
    public int? cargoXAsignacion { get; set; }
    public decimal? montoCargoXAsig { get; set; }
    public decimal? exonerado { get; set; }
    public decimal? inafecto { get; set; }
    public decimal? exportacion { get; set; }
    public decimal? gratuitas { get; set; }
    public int? docuId { get; set; }
    public int? notaId { get; set; }
}
