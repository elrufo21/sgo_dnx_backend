
IF OBJECT_ID(N'dbo.uspListarArchivosWEB', N'P') IS NULL
    EXEC(N'CREATE PROCEDURE dbo.uspListarArchivosWEB AS BEGIN SET NOCOUNT ON; END');
GO
ALTER PROCEDURE dbo.uspListarArchivosWEB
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

    SELECT d.DetalleId, d.DetalleMovimiento AS Movimiento,
           ISNULL(d.DetalleConcepto, '') AS Descripcion,
           ISNULL(d.DetalleMonto, 0) AS Importe,
           ISNULL(c.CajaEncargado, '') AS Encargado,
           ISNULL(d.RutaImagen, '') AS RutaImagen
      FROM dbo.CajaDetalle d
      INNER JOIN dbo.Caja c ON c.CajaId = d.CajaId
     WHERE d.DetalleFecha >= @FechaInicio
       AND d.DetalleFecha < DATEADD(day, 1, @FechaFin)
       AND d.NotaId = 0
       AND (d.DetalleMovimiento = 'SALIDA'
            OR (d.DetalleMovimiento = 'INGRESO' AND d.Vista = ''))
     ORDER BY d.DetalleId DESC;
END;
GO
