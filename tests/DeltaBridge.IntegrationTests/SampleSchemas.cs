namespace DeltaBridge.IntegrationTests;

/// <summary>
/// Two versions of a small sales database. "Source" is the new release and
/// "Target" is production; the differences mirror the ones in the UI prototype, plus a few
/// that exercise the sync script: an identity change (a rebuild of dbo.Supplier, which has an
/// incoming foreign key and a trigger), a column used by a check (Customer.Discount) and a
/// column used by a computed column (Orders.Total).
/// </summary>
internal static class SampleSchemas
{
    public const string Source = """
        CREATE SCHEMA sales;
        GO
        CREATE TABLE dbo.LoyaltyTier (
            LoyaltyTierId TINYINT NOT NULL CONSTRAINT PK_LoyaltyTier PRIMARY KEY,
            Name NVARCHAR(30) NOT NULL,
            MinSpend DECIMAL(19, 4) NOT NULL CHECK (MinSpend >= 0)
        );
        CREATE TABLE dbo.Customer (
            CustomerId INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Customer PRIMARY KEY CLUSTERED,
            FirstName NVARCHAR(50) NOT NULL,
            LastName NVARCHAR(50) NOT NULL,
            Email NVARCHAR(256) NOT NULL,
            Phone VARCHAR(20) NULL,
            LoyaltyTier TINYINT NOT NULL CONSTRAINT DF_Customer_LoyaltyTier DEFAULT (0),
            Discount DECIMAL(5, 2) NULL CONSTRAINT CK_Customer_Discount CHECK (Discount >= 0),
            CreatedAt DATETIME2(3) NOT NULL DEFAULT (SYSUTCDATETIME())
        );
        CREATE UNIQUE NONCLUSTERED INDEX IX_Customer_Email ON dbo.Customer (Email) INCLUDE (FirstName, LastName);
        CREATE TABLE dbo.Orders (
            OrderId INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Orders PRIMARY KEY,
            CustomerId INT NOT NULL CONSTRAINT FK_Orders_Customer REFERENCES dbo.Customer (CustomerId),
            OrderDate DATETIME2(3) NOT NULL,
            Status TINYINT NOT NULL,
            Total DECIMAL(19, 4) NOT NULL,
            TotalWithTax AS (Total * 1.2) PERSISTED
        );
        CREATE INDEX IX_Orders_Date ON dbo.Orders (OrderDate DESC) WHERE Status > 0;
        CREATE TABLE dbo.Product (
            ProductId INT IDENTITY(1, 1) NOT NULL PRIMARY KEY,
            Sku VARCHAR(32) NOT NULL CONSTRAINT UQ_Product_Sku UNIQUE,
            Price DECIMAL(19, 4) NOT NULL DEFAULT (0)
        );
        CREATE TABLE dbo.Supplier (
            SupplierId INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Supplier PRIMARY KEY,
            Name NVARCHAR(100) NOT NULL,
            IsActive BIT NOT NULL CONSTRAINT DF_Supplier_IsActive DEFAULT (1)
        );
        CREATE TABLE dbo.SupplierContact (
            SupplierContactId INT NOT NULL CONSTRAINT PK_SupplierContact PRIMARY KEY,
            SupplierId INT NOT NULL CONSTRAINT FK_SupplierContact_Supplier REFERENCES dbo.Supplier (SupplierId),
            Email NVARCHAR(256) NOT NULL
        );
        GO
        CREATE TRIGGER dbo.trg_Supplier_Touch ON dbo.Supplier AFTER INSERT
        AS SET NOCOUNT ON;
        GO
        CREATE VIEW dbo.vw_CustomerOrders AS
        SELECT c.CustomerId, c.LoyaltyTier, o.OrderId, o.Total
        FROM dbo.Customer AS c JOIN dbo.Orders AS o ON o.CustomerId = c.CustomerId;
        GO
        CREATE VIEW sales.vw_MonthlyRevenue AS
        SELECT DATEFROMPARTS(YEAR(OrderDate), MONTH(OrderDate), 1) AS [Month], SUM(Total) AS Revenue
        FROM dbo.Orders GROUP BY DATEFROMPARTS(YEAR(OrderDate), MONTH(OrderDate), 1);
        GO
        -- Same logic as the target version; only formatting and comments differ.
        CREATE PROCEDURE dbo.usp_GetCustomer @CustomerId INT
        AS
            SELECT CustomerId, Email   -- the columns callers need
            FROM   dbo.Customer
            WHERE  CustomerId = @CustomerId;
        GO
        CREATE PROCEDURE dbo.usp_PlaceOrder @CustomerId INT, @Total DECIMAL(19, 4)
        AS
        BEGIN
            SET NOCOUNT ON;
            SET XACT_ABORT ON;
            INSERT INTO dbo.Orders (CustomerId, OrderDate, Status, Total) VALUES (@CustomerId, SYSUTCDATETIME(), 1, @Total);
        END
        GO
        CREATE FUNCTION dbo.fn_OrderTotal (@OrderId INT) RETURNS DECIMAL(19, 4)
        AS BEGIN RETURN (SELECT Total FROM dbo.Orders WHERE OrderId = @OrderId) END
        GO
        CREATE TRIGGER dbo.trg_Orders_Audit ON dbo.Orders AFTER UPDATE
        AS SET NOCOUNT ON;
        """;

    public const string Target = """
        CREATE TABLE dbo.Customer (
            CustomerId INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Customer PRIMARY KEY CLUSTERED,
            FirstName NVARCHAR(50) NOT NULL,
            LastName NVARCHAR(50) NOT NULL,
            Email NVARCHAR(100) NOT NULL,
            Phone VARCHAR(20) NULL,
            Discount DECIMAL(4, 2) NULL CONSTRAINT CK_Customer_Discount CHECK (Discount >= 0),
            CreatedAt DATETIME2(3) NOT NULL DEFAULT (SYSUTCDATETIME())
        );
        CREATE TABLE dbo.Orders (
            OrderId INT IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Orders PRIMARY KEY,
            CustomerId INT NOT NULL CONSTRAINT FK_Orders_Customer REFERENCES dbo.Customer (CustomerId),
            OrderDate DATETIME2(3) NOT NULL,
            Status VARCHAR(20) NOT NULL,
            Total DECIMAL(18, 4) NOT NULL,
            TotalWithTax AS (Total * 1.2) PERSISTED,
            LegacyCode CHAR(8) NULL
        );
        CREATE INDEX IX_Orders_Date ON dbo.Orders (OrderDate DESC) WHERE Status > '';
        CREATE TABLE dbo.Product (
            ProductId INT IDENTITY(1, 1) NOT NULL PRIMARY KEY,
            Sku VARCHAR(32) NOT NULL CONSTRAINT UQ_Product_Sku UNIQUE,
            Price DECIMAL(19, 4) NOT NULL DEFAULT (0)
        );
        CREATE TABLE dbo.OrderAudit_old (OrderId INT NOT NULL, ChangedAt DATETIME NOT NULL);
        CREATE TABLE dbo.Supplier (
            SupplierId INT NOT NULL CONSTRAINT PK_Supplier PRIMARY KEY,
            Name NVARCHAR(100) NOT NULL,
            IsActive BIT NOT NULL CONSTRAINT DF_Supplier_IsActive DEFAULT (1)
        );
        CREATE TABLE dbo.SupplierContact (
            SupplierContactId INT NOT NULL CONSTRAINT PK_SupplierContact PRIMARY KEY,
            SupplierId INT NOT NULL CONSTRAINT FK_SupplierContact_Supplier REFERENCES dbo.Supplier (SupplierId),
            Email NVARCHAR(256) NOT NULL
        );
        GO
        CREATE TRIGGER dbo.trg_Supplier_Touch ON dbo.Supplier AFTER INSERT
        AS SET NOCOUNT ON;
        GO
        CREATE VIEW dbo.vw_CustomerOrders AS
        SELECT c.CustomerId, o.OrderId, o.Total
        FROM dbo.Customer AS c JOIN dbo.Orders AS o ON o.CustomerId = c.CustomerId;
        GO
        CREATE PROCEDURE [dbo].[usp_GetCustomer] @CustomerId INT AS SELECT CustomerId, Email FROM dbo.Customer WHERE CustomerId = @CustomerId;
        GO
        CREATE PROCEDURE dbo.usp_PlaceOrder @CustomerId INT, @Total DECIMAL(19, 4)
        AS
        BEGIN
            SET NOCOUNT ON;
            INSERT INTO dbo.Orders (CustomerId, OrderDate, Status, Total) VALUES (@CustomerId, GETDATE(), 'New', @Total);
        END
        GO
        CREATE PROCEDURE dbo.usp_LegacyExport AS SELECT OrderId, LegacyCode FROM dbo.Orders WHERE LegacyCode IS NOT NULL;
        GO
        CREATE FUNCTION dbo.fn_OrderTotal (@OrderId INT) RETURNS DECIMAL(19, 4)
        AS BEGIN RETURN (SELECT Total FROM dbo.Orders WHERE OrderId = @OrderId) END
        GO
        CREATE TRIGGER dbo.trg_Orders_Audit ON dbo.Orders AFTER UPDATE
        AS SET NOCOUNT ON;
        """;
}
