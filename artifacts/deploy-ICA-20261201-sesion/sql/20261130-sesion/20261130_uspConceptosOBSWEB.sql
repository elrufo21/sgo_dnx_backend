
IF OBJECT_ID(N'dbo.uspConceptosOBSWEB', N'P') IS NULL
    EXEC(N'CREATE PROCEDURE dbo.uspConceptosOBSWEB AS BEGIN SET NOCOUNT ON; END');
GO
ALTER PROCEDURE dbo.uspConceptosOBSWEB
    @Concepto varchar(40),
    @FechaInicio date,
    @FechaFin date
AS
BEGIN
    SET NOCOUNT ON;
    IF @FechaInicio IS NULL OR @FechaFin IS NULL OR @FechaInicio > @FechaFin OR @FechaFin = '99991231'
    BEGIN
        RAISERROR('El rango de fechas no es valido.', 16, 1);
        RETURN;
    END;
    SELECT n.NotaFechaPago AS Emision, ISNULL(n.NotaSerie, '') + '-' + ISNULL(n.NotaNumero, '') AS Documento,
           n.NotaId, ISNULL(n.ConceptoOBS, '') AS ConceptoOBS, ISNULL(c.ClienteCodigo, '') AS Codigo,
           ISNULL(c.ClienteRazon, '') AS Cliente, ISNULL(n.NotaTotal, 0) AS Total, ISNULL(n.NotaUsuario, '') AS Usuario
      FROM dbo.NotaPedido n
      INNER JOIN dbo.Cliente c ON c.ClienteId = n.ClienteId
     WHERE n.ConceptoOBS = @Concepto
       AND n.NotaFechaPago >= @FechaInicio AND n.NotaFechaPago < DATEADD(day, 1, @FechaFin)
     ORDER BY n.NotaId DESC;
    SELECT DISTINCT n.ConceptoOBS AS Concepto
      FROM dbo.NotaPedido n
     WHERE n.ConceptoOBS LIKE 'PUNTOS A %'
     ORDER BY n.ConceptoOBS;
END;
GO
