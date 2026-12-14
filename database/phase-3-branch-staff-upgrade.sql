/*
  Phase 3 schema upgrade for an existing CourierTrackingDb created by the earlier starter.
  Back up the database before running. Safe to execute more than once.
*/
IF OBJECT_ID(N'dbo.Branches', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Branches
    (
        Id uniqueidentifier NOT NULL CONSTRAINT PK_Branches PRIMARY KEY,
        Code nvarchar(20) NOT NULL,
        Name nvarchar(120) NOT NULL,
        City nvarchar(100) NOT NULL,
        Address nvarchar(300) NOT NULL,
        IsActive bit NOT NULL CONSTRAINT DF_Branches_IsActive DEFAULT (1),
        CreatedUtc datetime2 NOT NULL
    );
    CREATE UNIQUE INDEX IX_Branches_Code ON dbo.Branches(Code);
END;
GO
IF COL_LENGTH(N'dbo.AspNetUsers', N'BranchId') IS NULL
    ALTER TABLE dbo.AspNetUsers ADD BranchId uniqueidentifier NULL;
GO
IF COL_LENGTH(N'dbo.Shipments', N'BranchId') IS NULL
    ALTER TABLE dbo.Shipments ADD BranchId uniqueidentifier NULL;
GO
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name=N'FK_AspNetUsers_Branches_BranchId')
    ALTER TABLE dbo.AspNetUsers ADD CONSTRAINT FK_AspNetUsers_Branches_BranchId FOREIGN KEY (BranchId) REFERENCES dbo.Branches(Id) ON DELETE NO ACTION;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name=N'IX_Shipments_BranchId' AND object_id=OBJECT_ID(N'dbo.Shipments'))
    CREATE INDEX IX_Shipments_BranchId ON dbo.Shipments(BranchId);
GO
IF NOT EXISTS (SELECT 1 FROM sys.foreign_keys WHERE name=N'FK_Shipments_Branches_BranchId')
    ALTER TABLE dbo.Shipments ADD CONSTRAINT FK_Shipments_Branches_BranchId FOREIGN KEY (BranchId) REFERENCES dbo.Branches(Id) ON DELETE NO ACTION;
GO
