/* Inicializa el indicador desactivado. Revisar y ejecutar en la base seleccionada. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF OBJECT_ID(N'dbo.Indicador', N'U') IS NULL OR OBJECT_ID(N'dbo.Compania', N'U') IS NULL
BEGIN
    RAISERROR('Se requieren dbo.Indicador y dbo.Compania.', 16, 1);
    RETURN;
END;
IF EXISTS (SELECT CompaniaId FROM dbo.Indicador WHERE Descripcion = 'EDITAR_PRODUCTOS_OBS' GROUP BY CompaniaId HAVING COUNT(*) > 1)
   OR EXISTS (SELECT 1 FROM dbo.Indicador WHERE Descripcion = 'EDITAR_PRODUCTOS_OBS' AND (CompaniaId IS NULL OR ISNULL(Area, '') <> 'VENTAS' OR TipoIndicador <> 1 OR IdIndicador IS NOT NULL OR ValorNum IS NULL OR ValorNum NOT IN (0, 1)))
BEGIN
    RAISERROR('El indicador tiene duplicados o datos incompatibles; revisar antes de continuar.', 16, 1);
    RETURN;
END;
BEGIN TRY
    BEGIN TRANSACTION;
    INSERT INTO dbo.Indicador (CompaniaId, Area, TipoIndicador, IdIndicador, Descripcion, ValorTexto1, ValorNum)
    SELECT c.CompaniaId, 'VENTAS', 1, NULL, 'EDITAR_PRODUCTOS_OBS', 'Permitir reemplazo de productos OBS conservando el total', 0
    FROM dbo.Compania c
    WHERE NOT EXISTS (SELECT 1 FROM dbo.Indicador i WITH (UPDLOCK, HOLDLOCK) WHERE i.CompaniaId = c.CompaniaId AND i.Descripcion = 'EDITAR_PRODUCTOS_OBS');
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    DECLARE @Mensaje nvarchar(4000);
    SET @Mensaje = ERROR_MESSAGE();
    RAISERROR('%s', 16, 1, @Mensaje);
    RETURN;
END CATCH;
SELECT CompaniaId, ValorNum FROM dbo.Indicador WHERE Descripcion = 'EDITAR_PRODUCTOS_OBS' ORDER BY CompaniaId;

/* Para activar una compañía, el administrador puede ejecutar por separado:
UPDATE dbo.Indicador SET ValorNum = 1, FechaActualizacion = GETDATE()
WHERE CompaniaId = <ID_COMPANIA> AND Area = 'VENTAS' AND TipoIndicador = 1
  AND IdIndicador IS NULL AND Descripcion = 'EDITAR_PRODUCTOS_OBS';
*/
