IF OBJECT_ID(N'dbo.uspRevertirCajaFacturaWEB', N'P') IS NULL
    EXEC(N'CREATE PROCEDURE dbo.uspRevertirCajaFacturaWEB AS BEGIN SET NOCOUNT ON; END');
GO
ALTER PROCEDURE dbo.uspRevertirCajaFacturaWEB
    @DocuId numeric(38,0),
    @UsuarioId int
AS
BEGIN
    SET NOCOUNT ON;
    -- REGLA_ESCRITORIO_20261130: coincide con uspinsertarNC para mercaderia.
    DECLARE @NotaId numeric(38,0), @FechaFactura date, @Concepto varchar(80),
            @ConceptoOBS varchar(80), @DetalleId numeric(38,0);

    SELECT @NotaId = d.NotaId, @FechaFactura = d.DocuEmision,
           @Concepto = n.NotaConcepto, @ConceptoOBS = n.ConceptoOBS
      FROM dbo.DocumentoVenta d
      INNER JOIN dbo.NotaPedido n ON n.NotaId = d.NotaId
     WHERE d.DocuId = @DocuId AND d.TipoCodigo = '01';

    IF @NotaId IS NULL
    BEGIN
        RAISERROR('No se encontro la factura o su nota para validar caja.', 16, 1);
        RETURN;
    END;

    IF @FechaFactura = CONVERT(date, GETDATE()) AND @Concepto = 'MERCADERIA'
    BEGIN
        IF @ConceptoOBS <> 'VENTA'
            SELECT TOP (1) @DetalleId = DetalleId FROM dbo.CajaDetalle
             WHERE NotaIdB = @NotaId ORDER BY DetalleId DESC;
        ELSE
            SELECT TOP (1) @DetalleId = DetalleId FROM dbo.CajaDetalle
             WHERE NotaId = @NotaId ORDER BY DetalleId DESC;

        DELETE FROM dbo.CajaDetalle WHERE DetalleId = @DetalleId;
        DELETE FROM dbo.CajaDetalle WHERE NotaIdB = @NotaId;
    END;
END;
GO
