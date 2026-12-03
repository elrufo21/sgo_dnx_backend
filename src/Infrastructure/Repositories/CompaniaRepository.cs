using Ecommerce.Application.Contracts.Companias;
using Ecommerce.Domain;
using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace Ecommerce.Infrastructure.Persistence.Repositories;

public class CompaniaRepository : ICompania
{
    private readonly string _connectionString;

    public CompaniaRepository(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Missing connection string: DefaultConnection");
    }

    public async Task<bool> InsertarAsync(Compania compania, CancellationToken cancellationToken = default)
    {
        const string sql = @"INSERT INTO Compania (
                                CompaniaRazonSocial,
                                CompaniaRUC,
                                CompaniaDireccion,
                                CompaniaTelefono,
                                CompaniaEmail,
                                CompaniaIniFecha,
                                CompaniaComercial,
                                CompaniaUserSecun,
                                ComapaniaPWD,
                                CompaniaPFX,
                                CompaniaClave,
                                CompaniaNomUBG,
                                CompaniaCodigoUBG,
                                CompaniaDistrito,
                                CompaniaDirecSunat,
                                ICBPER,
                                TokenApi,
                                ClienIdToken)
                              OUTPUT INSERTED.CompaniaId
                              VALUES (
                                @CompaniaRazonSocial,
                                @CompaniaRUC,
                                @CompaniaDireccion,
                                @CompaniaTelefono,
                                @CompaniaEmail,
                                @CompaniaIniFecha,
                                @CompaniaComercial,
                                @CompaniaUserSecun,
                                @ComapaniaPWD,
                                @CompaniaPFX,
                                @CompaniaClave,
                                @CompaniaNomUBG,
                                @CompaniaCodigoUBG,
                                @CompaniaDistrito,
                                @CompaniaDirecSunat,
                                @ICBPER,
                                @TokenApi,
                                @ClienIdToken)";

        await using var con = new SqlConnection(_connectionString);
        await con.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await con.BeginTransactionAsync(cancellationToken);
        await using var cmd = new SqlCommand(sql, con, transaction);
        AddParameters(cmd, compania);
        var id = Convert.ToInt32(await cmd.ExecuteScalarAsync(cancellationToken));
        await GuardarConfiguracionAsync(con, transaction, id, compania, cancellationToken, inicializarIndicadoresPredeterminados: true);
        await transaction.CommitAsync(cancellationToken);
        return id > 0;
    }

    public async Task<bool> EditarAsync(int id, Compania compania, CancellationToken cancellationToken = default)
    {
        const string sql = @"UPDATE Compania SET
                                CompaniaRazonSocial = @CompaniaRazonSocial,
                                CompaniaRUC = @CompaniaRUC,
                                CompaniaDireccion = @CompaniaDireccion,
                                CompaniaTelefono = @CompaniaTelefono,
                                CompaniaEmail = @CompaniaEmail,
                                CompaniaIniFecha = @CompaniaIniFecha,
                                CompaniaComercial = @CompaniaComercial,
                                CompaniaUserSecun = @CompaniaUserSecun,
                                ComapaniaPWD = @ComapaniaPWD,
                                CompaniaPFX = @CompaniaPFX,
                                CompaniaClave = @CompaniaClave,
                                CompaniaNomUBG = @CompaniaNomUBG,
                                CompaniaCodigoUBG = @CompaniaCodigoUBG,
                                CompaniaDistrito = @CompaniaDistrito,
                                CompaniaDirecSunat = @CompaniaDirecSunat,
                                ICBPER = @ICBPER,
                                TokenApi = @TokenApi,
                                ClienIdToken = @ClienIdToken
                              WHERE CompaniaId = @Id";

        await using var con = new SqlConnection(_connectionString);
        await con.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await con.BeginTransactionAsync(cancellationToken);
        await using var cmd = new SqlCommand(sql, con, transaction);
        cmd.Parameters.AddWithValue("@Id", id);
        AddParameters(cmd, compania);
        var rows = await cmd.ExecuteNonQueryAsync(cancellationToken);
        if (rows == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        await GuardarConfiguracionAsync(con, transaction, id, compania, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> ActualizarBoletaPorLoteAsync(int id, bool boletaPorLote, CancellationToken cancellationToken = default)
    {
        await using var con = new SqlConnection(_connectionString);
        await con.OpenAsync(cancellationToken);
        return await GuardarIndicadorAsync(con, null, id, "VENTAS", "BOLETA_POR_LOTE", 1, null, boletaPorLote ? 1 : 0, null, cancellationToken);
    }

    public async Task<bool> ActualizarFlagCapturaAsync(int id, bool flagCaptura, CancellationToken cancellationToken = default)
    {
        await using var con = new SqlConnection(_connectionString);
        await con.OpenAsync(cancellationToken);
        return await GuardarIndicadorAsync(con, null, id, "VENTAS", "CAPTURA_HTML", 1, null, flagCaptura ? 1 : 0, null, cancellationToken);
    }

    public async Task<bool> ActualizarListaProductosTablaAsync(int id, bool listaProductosTabla, CancellationToken cancellationToken = default)
    {
        await using var con = new SqlConnection(_connectionString);
        await con.OpenAsync(cancellationToken);
        return await GuardarIndicadorAsync(con, null, id, "VENTAS", "ListaProductosTabla", 1, null, listaProductosTabla ? 1 : 0, null, cancellationToken);
    }

    public async Task<bool> ActualizarEditarProductosObsAsync(int id, bool editarProductosObs, CancellationToken cancellationToken = default)
    {
        await using var con = new SqlConnection(_connectionString);
        await con.OpenAsync(cancellationToken);
        return await GuardarIndicadorAsync(con, null, id, "VENTAS", "EDITAR_PRODUCTOS_OBS", 1, "Permitir reemplazo de productos OBS conservando el total", editarProductosObs ? 1 : 0, null, cancellationToken);
    }

    public async Task<ActualizarConfiguracionCajaResult> ActualizarConfiguracionCajaAsync(
        int id,
        bool flagCaja,
        string? correosAdmin,
        int diasMaxDep,
        bool? flagAsistencia = null,
        CancellationToken cancellationToken = default)
    {
        if (diasMaxDep is < 0 or > 3650) return ActualizarConfiguracionCajaResult.CompaniaNoEncontrada;
        await using var con = new SqlConnection(_connectionString);
        await con.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await con.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        if (await TieneCajasAbiertasAsync(con, transaction, id, cancellationToken))
        {
            await transaction.RollbackAsync(cancellationToken);
            return ActualizarConfiguracionCajaResult.CajasAbiertas;
        }

        var existe = await GuardarIndicadorAsync(con, transaction, id, "CAJA", "MULTIPLES_CAJAS", 1, null, flagCaja ? 1 : 0, null, cancellationToken);
        if (!existe)
        {
            await transaction.RollbackAsync(cancellationToken);
            return ActualizarConfiguracionCajaResult.CompaniaNoEncontrada;
        }

        await GuardarIndicadorAsync(con, transaction, id, "CORREO", "CORREOS_ADMIN", 3, correosAdmin?.Trim(), null, null, cancellationToken);
        await GuardarIndicadorAsync(con, transaction, id, "CAJA", "DIAS_MAX_DEPOSITO", 2, null, diasMaxDep, null, cancellationToken);
        if (flagAsistencia.HasValue)
            await GuardarIndicadorAsync(con, transaction, id, "CAJA", "ASISTENCIA", 1, "Exigir asistencia en ventas y caja", flagAsistencia.Value ? 1 : 0, null, cancellationToken);
        await using (var legacy = new SqlCommand("UPDATE dbo.Compania SET DiasMaxDep = @DiasMaxDep WHERE CompaniaId = @CompaniaId;", con, transaction))
        {
            legacy.Parameters.AddWithValue("@CompaniaId", id);
            legacy.Parameters.AddWithValue("@DiasMaxDep", diasMaxDep);
            await legacy.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return ActualizarConfiguracionCajaResult.Actualizado;
    }

    public async Task<bool> TieneCajasAbiertasAsync(int id, CancellationToken cancellationToken = default)
    {
        await using var con = new SqlConnection(_connectionString);
        await con.OpenAsync(cancellationToken);
        return await TieneCajasAbiertasAsync(con, null, id, cancellationToken);
    }

    private static async Task<bool> TieneCajasAbiertasAsync(
        SqlConnection con,
        SqlTransaction? transaction,
        int companiaId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT CASE WHEN EXISTS (
                SELECT 1
                  FROM dbo.Caja c WITH (UPDLOCK, HOLDLOCK)
                  INNER JOIN dbo.Usuarios u ON u.UsuarioID = c.UsuarioId
                  INNER JOIN dbo.Personal p ON p.PersonalId = u.PersonalId
                 WHERE p.CompaniaId = @CompaniaId
                   AND UPPER(LTRIM(RTRIM(ISNULL(c.CajaEstado, '')))) = 'ACTIVO'
            ) THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END;
            """;
        await using var cmd = new SqlCommand(sql, con, transaction);
        cmd.Parameters.Add("@CompaniaId", SqlDbType.Int).Value = companiaId;
        return Convert.ToBoolean(await cmd.ExecuteScalarAsync(cancellationToken));
    }

    public async Task<bool> EliminarAsync(int id, CancellationToken cancellationToken = default)
    {
        const string sql = """
            DELETE FROM dbo.Indicador WHERE CompaniaId = @Id;
            DELETE FROM dbo.Compania WHERE CompaniaId = @Id;
            """;
        await using var con = new SqlConnection(_connectionString);
        await con.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await con.BeginTransactionAsync(cancellationToken);
        await using var cmd = new SqlCommand(sql, con, transaction);
        cmd.Parameters.AddWithValue("@Id", id);
        var rows = await cmd.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return rows > 0;
    }

    public async Task<IReadOnlyList<Compania>> ListarAsync(int page = 1, int pageSize = 50, CancellationToken cancellationToken = default)
    {
        (page, pageSize) = NormalizePagination(page, pageSize);
        const string sql = @";WITH Companias AS (
                             SELECT CompaniaId,
                                    CompaniaRazonSocial,
                                    CompaniaRUC,
                                    CompaniaDireccion,
                                    CompaniaTelefono,
                                    CompaniaEmail,
                                    CompaniaIniFecha,
                                    CompaniaComercial,
                                    CompaniaUserSecun,
                                    ComapaniaPWD,
                                    CompaniaPFX,
                                    CompaniaClave,
                                    CompaniaNomUBG,
                                    CompaniaCodigoUBG,
                                    CompaniaDistrito,
                                    CompaniaDirecSunat,
                                    ICBPER,
                                    TokenApi,
                                    ClienIdToken,
                                    Configuracion.RenovacionOSE,
                                    Configuracion.RenovacionFirma,
                                    Configuracion.RenovacionSome,
                                    Configuracion.FechaRenovacion,
                                    Configuracion.DescuentoMax,
                                    Configuracion.CorreoSGO,
                                    Configuracion.PasswordCorreo,
                                    Configuracion.CorreosAdmin,
                                    COALESCE(Configuracion.DiasMaxDep, Compania.DiasMaxDep, 7) AS DiasMaxDep,
                                    CAST(COALESCE(Configuracion.BoletaPorLote, 1) AS bit) AS BoletaPorLote,
                                    CAST(COALESCE(Configuracion.FlagCaptura, 0) AS bit) AS FlagCaptura,
                                    CAST(COALESCE(Configuracion.ListaProductosTabla, 0) AS bit) AS ListaProductosTabla,
                                    CAST(COALESCE(Configuracion.EditarProductosObs, 0) AS bit) AS EditarProductosObs,
                                    CAST(COALESCE(Configuracion.FlagCaja, 0) AS bit) AS FlagCaja,
                                    CAST(COALESCE(Configuracion.FlagAsistencia, 1) AS bit) AS FlagAsistencia,
                                    ROW_NUMBER() OVER (ORDER BY CompaniaId DESC) AS RowNum
                             FROM Compania
                             OUTER APPLY
                             (
                                 SELECT
                                     MAX(CASE WHEN Area = 'CONFIGURACION' AND TipoIndicador = 3 AND Descripcion = 'FECHA_RENOVACION' THEN ValorTexto1 END) AS FechaRenovacion,
                                     MAX(CASE WHEN Area = 'VENTAS' AND TipoIndicador = 2 AND Descripcion = 'DESCUENTO_MAXIMO' THEN ValorDecimal END) AS DescuentoMax,
                                     MAX(CASE WHEN Area = 'CORREO' AND TipoIndicador = 3 AND Descripcion = 'CORREO_SGO' THEN ValorTexto1 END) AS CorreoSGO,
                                     MAX(CASE WHEN Area = 'CORREO' AND TipoIndicador = 3 AND Descripcion = 'PASSWORD_CORREO' THEN ValorTexto1 END) AS PasswordCorreo,
                                     MAX(CASE WHEN Area = 'CORREO' AND TipoIndicador = 3 AND Descripcion = 'CORREOS_ADMIN' THEN ValorTexto1 END) AS CorreosAdmin,
                                     MAX(CASE WHEN Area = 'CONFIGURACION' AND TipoIndicador = 3 AND Descripcion = 'RENOVACION_OSE' THEN ValorTexto1 END) AS RenovacionOSE,
                                     MAX(CASE WHEN Area = 'CONFIGURACION' AND TipoIndicador = 3 AND Descripcion = 'RENOVACION_FIRMA' THEN ValorTexto1 END) AS RenovacionFirma,
                                     MAX(CASE WHEN Area = 'CONFIGURACION' AND TipoIndicador = 3 AND Descripcion = 'RENOVACION_SOME' THEN ValorTexto1 END) AS RenovacionSome,
                                     MAX(CASE WHEN Area = 'VENTAS' AND TipoIndicador = 1 AND Descripcion = 'BOLETA_POR_LOTE' THEN ValorNum END) AS BoletaPorLote,
                                     MAX(CASE WHEN Area = 'VENTAS' AND TipoIndicador = 1 AND Descripcion = 'CAPTURA_HTML' THEN ValorNum END) AS FlagCaptura,
                                     MAX(CASE WHEN Area = 'VENTAS' AND TipoIndicador = 1 AND Descripcion = 'ListaProductosTabla' THEN ValorNum END) AS ListaProductosTabla,
                                     MAX(CASE WHEN Area = 'VENTAS' AND TipoIndicador = 1 AND IdIndicador IS NULL AND Descripcion = 'EDITAR_PRODUCTOS_OBS' THEN ValorNum END) AS EditarProductosObs,
                                     MAX(CASE WHEN Area = 'CAJA' AND TipoIndicador = 1 AND Descripcion = 'MULTIPLES_CAJAS' THEN ValorNum END) AS FlagCaja,
                                     MAX(CASE WHEN Area = 'CAJA' AND TipoIndicador = 1 AND Descripcion = 'ASISTENCIA' THEN ValorNum END) AS FlagAsistencia,
                                     MAX(CASE WHEN Area = 'CAJA' AND TipoIndicador = 2 AND Descripcion = 'DIAS_MAX_DEPOSITO' THEN ValorNum END) AS DiasMaxDep
                                 FROM dbo.Indicador
                                 WHERE CompaniaId = Compania.CompaniaId
                                   AND IdIndicador IS NULL
                             ) Configuracion
                             )
                             SELECT *
                             FROM Companias
                             WHERE RowNum BETWEEN @Start AND @End
                             ORDER BY RowNum;";

        await using var con = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, con);
        cmd.Parameters.AddWithValue("@Start", ((page - 1) * pageSize) + 1);
        cmd.Parameters.AddWithValue("@End", page * pageSize);
        await con.OpenAsync(cancellationToken);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        var lista = new List<Compania>();
        while (await reader.ReadAsync(cancellationToken))
        {
            lista.Add(new Compania
            {
                CompaniaId = Convert.ToInt32(reader["CompaniaId"]),
                CompaniaRazonSocial = reader["CompaniaRazonSocial"].ToString(),
                CompaniaRUC = reader["CompaniaRUC"].ToString(),
                CompaniaDireccion = reader["CompaniaDireccion"].ToString(),
                CompaniaTelefono = reader["CompaniaTelefono"].ToString(),
                CompaniaEmail = reader["CompaniaEmail"].ToString(),
                CompaniaIniFecha = reader["CompaniaIniFecha"].ToString(),
                CompaniaComercial = reader["CompaniaComercial"].ToString(),
                CompaniaUserSecun = reader["CompaniaUserSecun"].ToString(),
                ComapaniaPWD = reader["ComapaniaPWD"].ToString(),
                CompaniaPFX = reader["CompaniaPFX"].ToString(),
                CompaniaClave = reader["CompaniaClave"].ToString(),
                CompaniaNomUBG = reader["CompaniaNomUBG"].ToString(),
                CompaniaCodigoUBG = reader["CompaniaCodigoUBG"].ToString(),
                CompaniaDistrito = reader["CompaniaDistrito"].ToString(),
                CompaniaDirecSunat = reader["CompaniaDirecSunat"].ToString(),
                ICBPER = reader["ICBPER"] == DBNull.Value ? null : Convert.ToDecimal(reader["ICBPER"]),
                TokenApi = reader["TokenApi"].ToString(),
                ClienIdToken = reader["ClienIdToken"].ToString(),
                FechaRenovacion = reader["FechaRenovacion"] == DBNull.Value ? null : Convert.ToDateTime(reader["FechaRenovacion"]),
                DescuentoMax = reader["DescuentoMax"] == DBNull.Value ? null : Convert.ToDecimal(reader["DescuentoMax"]),
                DiasMaxDep = Convert.ToInt32(reader["DiasMaxDep"]),
                RenovacionOSE = reader["RenovacionOSE"] == DBNull.Value ? null : Convert.ToDateTime(reader["RenovacionOSE"]),
                RenovacionFirma = reader["RenovacionFirma"] == DBNull.Value ? null : Convert.ToDateTime(reader["RenovacionFirma"]),
                RenovacionSome = reader["RenovacionSome"] == DBNull.Value ? null : Convert.ToDateTime(reader["RenovacionSome"]),
                CorreoSGO = reader["CorreoSGO"].ToString(),
                PasswordCorreo = reader["PasswordCorreo"].ToString(),
                CorreosAdmin = reader["CorreosAdmin"].ToString(),
                BoletaPorLote = reader["BoletaPorLote"] != DBNull.Value && Convert.ToBoolean(reader["BoletaPorLote"]),
                FlagCaptura = reader["FlagCaptura"] != DBNull.Value && Convert.ToBoolean(reader["FlagCaptura"]),
                ListaProductosTabla = reader["ListaProductosTabla"] != DBNull.Value && Convert.ToBoolean(reader["ListaProductosTabla"]),
                EditarProductosObs = reader["EditarProductosObs"] != DBNull.Value && Convert.ToBoolean(reader["EditarProductosObs"]),
                FlagCaja = reader["FlagCaja"] != DBNull.Value && Convert.ToBoolean(reader["FlagCaja"]),
                FlagAsistencia = reader["FlagAsistencia"] != DBNull.Value && Convert.ToBoolean(reader["FlagAsistencia"])
            });
        }

        return lista;
    }

    public async Task<IReadOnlyList<EGeneral>> ListarComboAsync(int page = 1, int pageSize = 50, CancellationToken cancellationToken = default)
    {
        (page, pageSize) = NormalizePagination(page, pageSize);
        const string sql = """
            ;WITH Companias AS (
                SELECT CompaniaId,
                       CompaniaRazonSocial,
                       ROW_NUMBER() OVER (ORDER BY CompaniaId DESC) AS RowNum
                FROM Compania
            )
            SELECT CompaniaId, CompaniaRazonSocial
            FROM Companias
            WHERE RowNum BETWEEN @Start AND @End
            ORDER BY RowNum;
            """;

        await using var con = new SqlConnection(_connectionString);
        await using var cmd = new SqlCommand(sql, con);
        cmd.Parameters.AddWithValue("@Start", ((page - 1) * pageSize) + 1);
        cmd.Parameters.AddWithValue("@End", page * pageSize);
        await con.OpenAsync(cancellationToken);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);

        var lista = new List<EGeneral>();
        while (await reader.ReadAsync(cancellationToken))
        {
            lista.Add(new EGeneral
            {
                Id = reader["CompaniaId"].ToString(),
                Nombre = reader["CompaniaRazonSocial"].ToString()
            });
        }

        return lista;
    }

    private static void AddParameters(SqlCommand cmd, Compania compania)
    {
        cmd.Parameters.AddWithValue("@CompaniaRazonSocial", (object?)compania.CompaniaRazonSocial ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@CompaniaRUC", (object?)compania.CompaniaRUC ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@CompaniaDireccion", (object?)compania.CompaniaDireccion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@CompaniaTelefono", (object?)compania.CompaniaTelefono ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@CompaniaEmail", (object?)compania.CompaniaEmail ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@CompaniaIniFecha", (object?)compania.CompaniaIniFecha ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@CompaniaComercial", (object?)compania.CompaniaComercial ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@CompaniaUserSecun", (object?)compania.CompaniaUserSecun ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ComapaniaPWD", (object?)compania.ComapaniaPWD ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@CompaniaPFX", (object?)compania.CompaniaPFX ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@CompaniaClave", (object?)compania.CompaniaClave ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@CompaniaNomUBG", (object?)compania.CompaniaNomUBG ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@CompaniaCodigoUBG", (object?)compania.CompaniaCodigoUBG ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@CompaniaDistrito", (object?)compania.CompaniaDistrito ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@CompaniaDirecSunat", (object?)compania.CompaniaDirecSunat ?? DBNull.Value);

        var icbperParam = cmd.Parameters.Add("@ICBPER", System.Data.SqlDbType.Decimal);
        icbperParam.Precision = 18;
        icbperParam.Scale = 2;
        icbperParam.Value = (object?)compania.ICBPER ?? DBNull.Value;

        cmd.Parameters.AddWithValue("@TokenApi", (object?)compania.TokenApi ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ClienIdToken", (object?)compania.ClienIdToken ?? DBNull.Value);

    }

    private static async Task GuardarConfiguracionAsync(SqlConnection con, SqlTransaction transaction, int companiaId, Compania compania, CancellationToken cancellationToken, bool inicializarIndicadoresPredeterminados = false)
    {
        await GuardarIndicadorAsync(con, transaction, companiaId, "CONFIGURACION", "FECHA_RENOVACION", 3, compania.FechaRenovacion?.ToString("yyyy-MM-dd"), null, null, cancellationToken);
        await GuardarIndicadorAsync(con, transaction, companiaId, "CONFIGURACION", "RENOVACION_OSE", 3, compania.RenovacionOSE?.ToString("yyyy-MM-dd"), null, null, cancellationToken);
        await GuardarIndicadorAsync(con, transaction, companiaId, "CONFIGURACION", "RENOVACION_FIRMA", 3, compania.RenovacionFirma?.ToString("yyyy-MM-dd"), null, null, cancellationToken);
        await GuardarIndicadorAsync(con, transaction, companiaId, "CONFIGURACION", "RENOVACION_SOME", 3, compania.RenovacionSome?.ToString("yyyy-MM-dd"), null, null, cancellationToken);
        await GuardarIndicadorAsync(con, transaction, companiaId, "VENTAS", "DESCUENTO_MAXIMO", 2, null, null, compania.DescuentoMax, cancellationToken);
        await GuardarIndicadorAsync(con, transaction, companiaId, "CORREO", "CORREO_SGO", 3, compania.CorreoSGO?.Trim(), null, null, cancellationToken);
        await GuardarIndicadorAsync(con, transaction, companiaId, "CORREO", "PASSWORD_CORREO", 3, compania.PasswordCorreo, null, null, cancellationToken);
        await GuardarIndicadorAsync(con, transaction, companiaId, "CORREO", "CORREOS_ADMIN", 3, compania.CorreosAdmin?.Trim(), null, null, cancellationToken);
        await GuardarIndicadorAsync(con, transaction, companiaId, "VENTAS", "BOLETA_POR_LOTE", 1, null, compania.BoletaPorLote ? 1 : 0, null, cancellationToken);
        await GuardarIndicadorAsync(con, transaction, companiaId, "VENTAS", "CAPTURA_HTML", 1, null, compania.FlagCaptura ? 1 : 0, null, cancellationToken);
        await GuardarIndicadorAsync(con, transaction, companiaId, "CAJA", "MULTIPLES_CAJAS", 1, null, compania.FlagCaja ? 1 : 0, null, cancellationToken);
        if (inicializarIndicadoresPredeterminados)
            await GuardarIndicadorAsync(con, transaction, companiaId, "CAJA", "ASISTENCIA", 1, "Exigir asistencia en ventas y caja", compania.FlagAsistencia ? 1 : 0, null, cancellationToken);
        if ((inicializarIndicadoresPredeterminados || compania.DiasMaxDep.HasValue) && compania.DiasMaxDep.GetValueOrDefault(7) is >= 0 and <= 3650)
        {
            var dias = compania.DiasMaxDep ?? 7;
            await GuardarIndicadorAsync(con, transaction, companiaId, "CAJA", "DIAS_MAX_DEPOSITO", 2, null, dias, null, cancellationToken);
            await using var legacy = new SqlCommand("UPDATE dbo.Compania SET DiasMaxDep = @DiasMaxDep WHERE CompaniaId = @CompaniaId;", con, transaction);
            legacy.Parameters.AddWithValue("@CompaniaId", companiaId);
            legacy.Parameters.AddWithValue("@DiasMaxDep", dias);
            await legacy.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task<bool> GuardarIndicadorAsync(
        SqlConnection con,
        SqlTransaction? transaction,
        int companiaId,
        string area,
        string descripcion,
        int tipoIndicador,
        string? valorTexto,
        int? valorNum,
        decimal? valorDecimal,
        CancellationToken cancellationToken)
    {
        const string sql = """
            IF NOT EXISTS (SELECT 1 FROM dbo.Compania WHERE CompaniaId = @CompaniaId)
            BEGIN
                SELECT CAST(0 AS bit);
                RETURN;
            END;

            UPDATE dbo.Indicador WITH (UPDLOCK, HOLDLOCK)
               SET Area = @Area,
                   TipoIndicador = @TipoIndicador,
                   ValorTexto1 = @ValorTexto1,
                   ValorNum = @ValorNum,
                   ValorDecimal = @ValorDecimal,
                   FechaActualizacion = SYSDATETIME()
             WHERE CompaniaId = @CompaniaId
               AND Descripcion = @Descripcion
               AND IdIndicador IS NULL;

            IF @@ROWCOUNT = 0
                INSERT INTO dbo.Indicador (CompaniaId, Area, TipoIndicador, IdIndicador, Descripcion, ValorTexto1, ValorNum, ValorDecimal)
                VALUES (@CompaniaId, @Area, @TipoIndicador, NULL, @Descripcion, @ValorTexto1, @ValorNum, @ValorDecimal);

            SELECT CAST(1 AS bit);
            """;

        await using var cmd = new SqlCommand(sql, con, transaction);
        cmd.Parameters.AddWithValue("@CompaniaId", companiaId);
        cmd.Parameters.AddWithValue("@Area", area);
        cmd.Parameters.AddWithValue("@Descripcion", descripcion);
        cmd.Parameters.AddWithValue("@TipoIndicador", tipoIndicador);
        cmd.Parameters.AddWithValue("@ValorTexto1", (object?)valorTexto ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@ValorNum", (object?)valorNum ?? DBNull.Value);
        var decimalParam = cmd.Parameters.Add("@ValorDecimal", System.Data.SqlDbType.Decimal);
        decimalParam.Precision = 18;
        decimalParam.Scale = 2;
        decimalParam.Value = (object?)valorDecimal ?? DBNull.Value;
        return Convert.ToBoolean(await cmd.ExecuteScalarAsync(cancellationToken));
    }

    private static (int page, int pageSize) NormalizePagination(int page, int pageSize)
    {
        var normalizedPage = page < 1 ? 1 : page;
        var normalizedPageSize = pageSize < 1 ? 1 : Math.Min(pageSize, 100);
        return (normalizedPage, normalizedPageSize);
    }
}
