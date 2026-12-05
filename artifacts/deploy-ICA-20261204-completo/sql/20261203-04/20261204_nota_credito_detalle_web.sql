/* Instalar en cada base utilizada por la API. No modifica datos ni procedimientos existentes. */
IF OBJECT_ID(N'dbo.uspNotaCreditoDetalleWeb', N'P') IS NULL
    EXEC(N'CREATE PROCEDURE dbo.uspNotaCreditoDetalleWeb AS RETURN 0');
GO
ALTER PROCEDURE dbo.uspNotaCreditoDetalleWeb
    @Id bigint,
    @CompaniaId int
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @Asociado varchar(80), @Referencia varchar(80), @OriginalId decimal(38,0);
    SELECT @Asociado = LTRIM(RTRIM(d.DocuAsociado)),
           @Referencia = NULLIF(LTRIM(RTRIM(d.DocuNroGuia)), '')
    FROM dbo.DocumentoVenta d
    WHERE d.DocuId = @Id AND d.CompaniaId = @CompaniaId AND d.TipoCodigo = '07';

    IF @Asociado NOT LIKE '%[^0-9]%' AND LEN(@Asociado) BETWEEN 1 AND 38
        SET @OriginalId = NULLIF(CONVERT(decimal(38,0), @Asociado), 0);

    IF @OriginalId IS NULL AND @Referencia IS NOT NULL
        SELECT @OriginalId = MIN(o.DocuId)
        FROM dbo.DocumentoVenta o
        WHERE o.CompaniaId = @CompaniaId AND o.TipoCodigo IN ('01', '03')
          AND @Referencia = LTRIM(RTRIM(o.DocuSerie)) + '-' + LTRIM(RTRIM(o.DocuNumero))
        HAVING COUNT(*) = 1;

    DECLARE @Cpe bit = CASE WHEN OBJECT_ID('dbo.DocumentoVentaCpeWeb', 'U') IS NULL THEN 0 ELSE 1 END;
    DECLARE @Sql nvarchar(max) = N'
    SELECT d.DocuId, d.DocuSerie, d.DocuNumero, d.DocuEmision, d.DocuNroGuia,
           d.DocuConcepto, d.DocuEstado, d.EstadoSunat, d.DocuUsuario,
           d.DocuSubTotal, d.DocuIgv, d.DocuTotal, ' +
       CASE WHEN @Cpe = 1 THEN N'COALESCE(NULLIF(LTRIM(RTRIM(w.ClienteRazon)), ''''), c.ClienteRazon)' ELSE N'c.ClienteRazon' END + N' AS ClienteRazon, ' +
       CASE WHEN @Cpe = 1 THEN N'COALESCE(NULLIF(LTRIM(RTRIM(w.ClienteRuc)), ''''), c.ClienteRuc)' ELSE N'c.ClienteRuc' END + N' AS ClienteRuc, ' +
       CASE WHEN @Cpe = 1 THEN N'COALESCE(NULLIF(LTRIM(RTRIM(w.ClienteDni)), ''''), c.ClienteDni)' ELSE N'c.ClienteDni' END + N' AS ClienteDni, ' +
       CASE WHEN @Cpe = 1 THEN N'COALESCE(NULLIF(LTRIM(RTRIM(w.DireccionFiscal)), ''''), c.ClienteDireccion)' ELSE N'c.ClienteDireccion' END + N' AS DireccionFiscal,
           company.CompaniaComercial, company.CompaniaEmail, d.DocuHash, d.DocuLetras, ' +
       CASE WHEN COL_LENGTH('dbo.DocumentoVenta', 'DocuGravada') IS NOT NULL THEN N'd.DocuGravada' ELSE N'NULL' END + N' AS DocuGravada, ' +
       CASE WHEN COL_LENGTH('dbo.DocumentoVenta', 'DocuDescuento') IS NOT NULL THEN N'd.DocuDescuento' ELSE N'NULL' END + N' AS DocuDescuento,
           d.ICBPER, original.TipoCodigo AS OriginalTipoCodigo, original.DocuSerie AS OriginalSerie,
           original.DocuNumero AS OriginalNumero, original.NotaId AS OriginalNotaId
    FROM dbo.DocumentoVenta d
    LEFT JOIN dbo.Cliente c ON c.ClienteId = d.ClienteId
    LEFT JOIN dbo.Compania company ON company.CompaniaId = d.CompaniaId ' +
       CASE WHEN @Cpe = 1 THEN N'LEFT JOIN dbo.DocumentoVentaCpeWeb w ON w.DocuId = d.DocuId ' ELSE N'' END + N'
    LEFT JOIN dbo.DocumentoVenta original ON original.DocuId = @OriginalId
         AND original.CompaniaId = d.CompaniaId AND original.TipoCodigo IN (''01'', ''03'')
    WHERE d.DocuId = @Id AND d.CompaniaId = @CompaniaId AND d.TipoCodigo = ''07'';

    SELECT dd.DetalleId, COALESCE(p.ProductoCodigo, matched.ProductoCodigo) AS ProductoCodigo,
           COALESCE(' + CASE WHEN COL_LENGTH('dbo.DetalleDocumento', 'DetalleDescripcion') IS NOT NULL
               THEN N'NULLIF(LTRIM(RTRIM(dd.DetalleDescripcion)), '''')' ELSE N'NULL' END + N', p.ProductoNombre, matched.ProductoNombre) AS ProductoNombre,
           dd.DetalleCantidad, dd.DetallPrecio, dd.DetalleImporte, dd.DetalleUM
    FROM dbo.DetalleDocumento dd
    INNER JOIN dbo.DocumentoVenta d ON d.DocuId = dd.DocuId
    LEFT JOIN dbo.Producto p ON p.IdProducto = dd.IdProducto
    LEFT JOIN dbo.DocumentoVenta original ON original.DocuId = @OriginalId
         AND original.CompaniaId = d.CompaniaId AND original.TipoCodigo IN (''01'', ''03'')
    OUTER APPLY (
        SELECT MIN(p2.ProductoCodigo) AS ProductoCodigo, MIN(p2.ProductoNombre) AS ProductoNombre
        FROM dbo.DetalleDocumento source
        INNER JOIN dbo.Producto p2 ON p2.IdProducto = source.IdProducto
        WHERE source.DocuId = original.DocuId AND source.DetalleCantidad = dd.DetalleCantidad
          AND source.DetallPrecio = dd.DetallPrecio
        HAVING COUNT(*) = 1
    ) matched
    WHERE d.DocuId = @Id AND d.CompaniaId = @CompaniaId AND d.TipoCodigo = ''07''
    ORDER BY dd.DetalleId;';

    EXEC sys.sp_executesql @Sql, N'@Id bigint, @CompaniaId int, @OriginalId decimal(38,0)',
         @Id = @Id, @CompaniaId = @CompaniaId, @OriginalId = @OriginalId;
END;
GO
