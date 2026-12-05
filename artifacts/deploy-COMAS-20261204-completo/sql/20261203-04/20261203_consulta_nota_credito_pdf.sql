/* Consulta de referencia para los datos adicionales del PDF de nota de crédito.
   Solo lectura: no crea ni modifica tablas ni procedimientos.
   El responsable de SQL debe indicar ambos parámetros antes de ejecutarla. */
DECLARE @CompaniaId int = NULL;
DECLARE @DocuId bigint = NULL;

IF @CompaniaId IS NULL OR @DocuId IS NULL
BEGIN
    RAISERROR('Indique CompaniaId y DocuId antes de consultar.', 16, 1);
    RETURN;
END;

SELECT d.DocuId, d.DocuSerie, d.DocuNumero, d.DocuEmision, d.DocuNroGuia,
       d.DocuConcepto, d.DocuHash, d.DocuLetras,
       d.ICBPER, d.DocuSubTotal, d.DocuIgv, d.DocuTotal,
       c.ClienteRazon, c.ClienteRuc, c.ClienteDni, c.ClienteDireccion,
       company.CompaniaComercial, company.CompaniaEmail
FROM dbo.DocumentoVenta d
LEFT JOIN dbo.Cliente c ON c.ClienteId = d.ClienteId
LEFT JOIN dbo.Compania company ON company.CompaniaId = d.CompaniaId
WHERE d.DocuId = @DocuId AND d.CompaniaId = @CompaniaId AND d.TipoCodigo = '07';

/* Los importes son opcionales en algunas estructuras de DocumentoVenta. */
DECLARE @ImportesSql nvarchar(max) = N'SELECT ' +
    CASE WHEN COL_LENGTH('dbo.DocumentoVenta', 'DocuGravada') IS NOT NULL THEN N'd.DocuGravada' ELSE N'NULL' END + N' AS DocuGravada, ' +
    CASE WHEN COL_LENGTH('dbo.DocumentoVenta', 'DocuDescuento') IS NOT NULL THEN N'd.DocuDescuento' ELSE N'NULL' END + N' AS DocuDescuento
    FROM dbo.DocumentoVenta d WHERE d.DocuId = @Id AND d.CompaniaId = @Company AND d.TipoCodigo = ''07'';';
EXEC sys.sp_executesql @ImportesSql, N'@Id bigint, @Company int', @Id = @DocuId, @Company = @CompaniaId;

SELECT dd.DetalleId, dd.DetalleCantidad, dd.DetallPrecio, dd.DetalleImporte, dd.DetalleUM
FROM dbo.DetalleDocumento dd
INNER JOIN dbo.DocumentoVenta d ON d.DocuId = dd.DocuId
WHERE d.DocuId = @DocuId AND d.CompaniaId = @CompaniaId AND d.TipoCodigo = '07'
ORDER BY dd.DetalleId;

/* La API usa el domicilio y la identidad histórica de CPE Web cuando existen. */
IF OBJECT_ID('dbo.DocumentoVentaCpeWeb', 'U') IS NOT NULL
    EXEC sys.sp_executesql
        N'SELECT w.ClienteRazon, w.ClienteRuc, w.ClienteDni, w.DireccionFiscal
          FROM dbo.DocumentoVentaCpeWeb w
          INNER JOIN dbo.DocumentoVenta d ON d.DocuId = w.DocuId
          WHERE d.DocuId = @Id AND d.CompaniaId = @Company AND d.TipoCodigo = ''07'';',
        N'@Id bigint, @Company int', @Id = @DocuId, @Company = @CompaniaId;
