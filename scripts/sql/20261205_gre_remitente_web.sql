-- Ejecutar en la base principal configurada en DefaultConnection de la API.
SET XACT_ABORT ON;

IF OBJECT_ID(N'dbo.GreRemitenteWeb', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.GreRemitenteWeb
    (
        GreId int IDENTITY(1,1) NOT NULL CONSTRAINT PK_GreRemitenteWeb PRIMARY KEY,
        CompaniaId int NOT NULL,
        UsuarioId int NOT NULL,
        EmisorRuc varchar(11) NOT NULL,
        EmisorNombre nvarchar(250) NOT NULL,
        Serie varchar(4) NOT NULL,
        Numero int NOT NULL,
        Estado varchar(16) NOT NULL CONSTRAINT DF_GreRemitenteWeb_Estado DEFAULT ('BORRADOR'),
        CreadoUtc datetime2(0) NOT NULL CONSTRAINT DF_GreRemitenteWeb_CreadoUtc DEFAULT (SYSUTCDATETIME()),
        Datos nvarchar(max) NOT NULL,
        CONSTRAINT UQ_GreRemitenteWeb_Documento UNIQUE (CompaniaId, Serie, Numero),
        CONSTRAINT CK_GreRemitenteWeb_Numero CHECK (Numero BETWEEN 1 AND 99999999)
    );
END;
