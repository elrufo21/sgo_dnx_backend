-- Instalar después de 20261205_gre_remitente_web.sql. Compatible con SQL Server 2008.
IF OBJECT_ID(N'dbo.GreRemitenteWeb', N'U') IS NULL
BEGIN
    RAISERROR('Primero instale la tabla dbo.GreRemitenteWeb.', 16, 1);
    RETURN;
END;
GO
IF OBJECT_ID(N'dbo.uspGreRemitenteEmisorWeb', N'P') IS NULL EXEC(N'CREATE PROCEDURE dbo.uspGreRemitenteEmisorWeb AS BEGIN SET NOCOUNT ON; END');
GO
ALTER PROCEDURE dbo.uspGreRemitenteEmisorWeb @CompaniaId int
AS
BEGIN
    SET NOCOUNT ON;
    SELECT LTRIM(RTRIM(CompaniaRUC)), COALESCE(NULLIF(LTRIM(RTRIM(CompaniaRazonSocial)), ''), LTRIM(RTRIM(CompaniaComercial)))
    FROM dbo.Compania WHERE CompaniaId = @CompaniaId;
END;
GO
IF OBJECT_ID(N'dbo.uspGreRemitenteGuardarWeb', N'P') IS NULL EXEC(N'CREATE PROCEDURE dbo.uspGreRemitenteGuardarWeb AS BEGIN SET NOCOUNT ON; END');
GO
ALTER PROCEDURE dbo.uspGreRemitenteGuardarWeb
    @CompaniaId int, @UsuarioId int, @EmisorRuc varchar(11), @EmisorNombre nvarchar(250),
    @Serie varchar(4), @Numero int, @Datos nvarchar(max)
AS
BEGIN
    SET NOCOUNT ON;
    INSERT INTO dbo.GreRemitenteWeb (CompaniaId, UsuarioId, EmisorRuc, EmisorNombre, Serie, Numero, Datos)
    OUTPUT INSERTED.GreId
    VALUES (@CompaniaId, @UsuarioId, @EmisorRuc, @EmisorNombre, @Serie, @Numero, @Datos);
END;
GO
IF OBJECT_ID(N'dbo.uspGreRemitenteObtenerWeb', N'P') IS NULL EXEC(N'CREATE PROCEDURE dbo.uspGreRemitenteObtenerWeb AS BEGIN SET NOCOUNT ON; END');
GO
ALTER PROCEDURE dbo.uspGreRemitenteObtenerWeb @CompaniaId int, @Serie varchar(4), @Numero int
AS
BEGIN
    SET NOCOUNT ON;
    SELECT GreId, EmisorRuc, EmisorNombre, Datos FROM dbo.GreRemitenteWeb
    WHERE CompaniaId = @CompaniaId AND Serie = @Serie AND Numero = @Numero;
END;
GO
IF OBJECT_ID(N'dbo.uspGreRemitenteListarWeb', N'P') IS NULL EXEC(N'CREATE PROCEDURE dbo.uspGreRemitenteListarWeb AS BEGIN SET NOCOUNT ON; END');
GO
ALTER PROCEDURE dbo.uspGreRemitenteListarWeb @CompaniaId int
AS
BEGIN
    SET NOCOUNT ON;
    SELECT GreId, Serie, Numero, Estado, CreadoUtc, Datos FROM dbo.GreRemitenteWeb
    WHERE CompaniaId = @CompaniaId ORDER BY GreId DESC;
END;
GO
