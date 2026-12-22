IF DB_ID(N'TicketTriage') IS NULL
    CREATE DATABASE TicketTriage;
GO

USE TicketTriage;
GO

IF OBJECT_ID(N'dbo.Tickets', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Tickets
    (
        Id UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_Tickets PRIMARY KEY,
        Title NVARCHAR(160) NOT NULL,
        Description NVARCHAR(4000) NOT NULL,
        CreatedAt DATETIMEOFFSET(7) NOT NULL,
        Category VARCHAR(20) NULL,
        Priority VARCHAR(10) NULL,
        Reason NVARCHAR(240) NULL,
        ClassificationSource VARCHAR(10) NULL,
        CONSTRAINT CK_Tickets_Classification CHECK
        (
            (Category IS NULL AND Priority IS NULL AND Reason IS NULL AND ClassificationSource IS NULL)
            OR
            (
                Category IS NOT NULL AND Category IN ('access', 'billing', 'integration', 'other')
                AND Priority IS NOT NULL AND Priority IN ('normal', 'high')
                AND Reason IS NOT NULL AND LEN(Reason) > 0
                AND ClassificationSource IS NOT NULL AND ClassificationSource IN ('demo', 'bedrock')
            )
        )
    );
END;
GO
