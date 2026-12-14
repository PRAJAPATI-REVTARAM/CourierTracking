/*
  CourierTracking Phase 4 schema upgrade for an EXISTING Phase 3 database.
  Back up the database first. Run once in SQL Server Management Studio.
  Demo branches/users/shipments are created by the Web app only in Development.
*/
IF OBJECT_ID(N'dbo.ShipmentAssignments', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ShipmentAssignments
    (
        Id uniqueidentifier NOT NULL CONSTRAINT PK_ShipmentAssignments PRIMARY KEY,
        ShipmentId uniqueidentifier NOT NULL,
        PickupStaffId nvarchar(450) NULL,
        DeliveryAgentId nvarchar(450) NULL,
        PickupScheduledUtc datetime2 NULL,
        PickedUpUtc datetime2 NULL,
        DispatchedUtc datetime2 NULL,
        OutForDeliveryUtc datetime2 NULL,
        UpdatedUtc datetime2 NOT NULL,
        CONSTRAINT FK_ShipmentAssignments_Shipments_ShipmentId FOREIGN KEY (ShipmentId) REFERENCES dbo.Shipments(Id),
        CONSTRAINT FK_ShipmentAssignments_AspNetUsers_PickupStaffId FOREIGN KEY (PickupStaffId) REFERENCES dbo.AspNetUsers(Id),
        CONSTRAINT FK_ShipmentAssignments_AspNetUsers_DeliveryAgentId FOREIGN KEY (DeliveryAgentId) REFERENCES dbo.AspNetUsers(Id)
    );
    CREATE UNIQUE INDEX IX_ShipmentAssignments_ShipmentId ON dbo.ShipmentAssignments(ShipmentId);
    CREATE INDEX IX_ShipmentAssignments_PickupStaffId ON dbo.ShipmentAssignments(PickupStaffId);
    CREATE INDEX IX_ShipmentAssignments_DeliveryAgentId ON dbo.ShipmentAssignments(DeliveryAgentId);
END;
GO
IF OBJECT_ID(N'dbo.ProofsOfDelivery', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.ProofsOfDelivery
    (
        Id uniqueidentifier NOT NULL CONSTRAINT PK_ProofsOfDelivery PRIMARY KEY,
        ShipmentId uniqueidentifier NOT NULL,
        RecipientName nvarchar(160) NOT NULL,
        DeliveryNotes nvarchar(1000) NULL,
        ProofStorageKey nvarchar(500) NULL,
        RecordedByUserId nvarchar(450) NOT NULL,
        ReceivedUtc datetime2 NOT NULL,
        CONSTRAINT FK_ProofsOfDelivery_Shipments_ShipmentId FOREIGN KEY (ShipmentId) REFERENCES dbo.Shipments(Id),
        CONSTRAINT FK_ProofsOfDelivery_AspNetUsers_RecordedByUserId FOREIGN KEY (RecordedByUserId) REFERENCES dbo.AspNetUsers(Id)
    );
    CREATE UNIQUE INDEX IX_ProofsOfDelivery_ShipmentId ON dbo.ProofsOfDelivery(ShipmentId);
    CREATE INDEX IX_ProofsOfDelivery_RecordedByUserId ON dbo.ProofsOfDelivery(RecordedByUserId);
END;
GO
PRINT 'CourierTracking Phase 4 schema upgrade completed.';
