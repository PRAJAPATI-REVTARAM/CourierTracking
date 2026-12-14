/*
  Phase 6 — delivery operations: custody, pickup and delivery attempts, delivery codes (OTP), dispatch manifests,
  proof-of-delivery files, exceptions (holds) and returns.

  Run once against an existing CourierTracking database after 07-phase5-operations-portal.sql
  (back it up and stop both apps first). Idempotent: every column, table, key and index is added only if missing,
  so running it twice is safe. New Development databases created by EnsureCreated already contain all of this.

  Existing data:
  - Shipments.HandlingBranchId (the branch currently holding the shipment) is set to the booking branch.
  - Existing tracking events keep a NULL recorder and branch (not captured before Phase 6).
  - Shipments already out for delivery have no attempt row; the first outcome recorded creates one.
  - Existing proofs of delivery keep their free-text storage key; OtpVerified is set to 0.
*/
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;       -- required for the filtered unique indexes below
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;

-- Shipments: custody, exceptions and returns -----------------------------------------------------------
IF COL_LENGTH(N'dbo.Shipments', N'HandlingBranchId') IS NULL
BEGIN
    ALTER TABLE dbo.[Shipments] ADD [HandlingBranchId] uniqueidentifier NULL;
    EXEC (N'UPDATE dbo.[Shipments] SET [HandlingBranchId] = [BranchId] WHERE [HandlingBranchId] IS NULL;');
END
IF COL_LENGTH(N'dbo.Shipments', N'HeldFromStatus') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [HeldFromStatus] nvarchar(32) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'ReturnReason') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ReturnReason] nvarchar(32) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'ReturnInitiatedUtc') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ReturnInitiatedUtc] datetime2 NULL;
IF COL_LENGTH(N'dbo.Shipments', N'ReturnedUtc') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ReturnedUtc] datetime2 NULL;
IF COL_LENGTH(N'dbo.Shipments', N'ReturnReceivedBy') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ReturnReceivedBy] nvarchar(160) NULL;
IF OBJECT_ID(N'dbo.FK_Shipments_Branches_HandlingBranchId', N'F') IS NULL
    EXEC (N'ALTER TABLE dbo.[Shipments] ADD CONSTRAINT [FK_Shipments_Branches_HandlingBranchId] FOREIGN KEY ([HandlingBranchId]) REFERENCES dbo.[Branches] ([Id]);');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Shipments_HandlingBranchId_Status' AND object_id = OBJECT_ID(N'dbo.Shipments'))
    EXEC (N'CREATE INDEX [IX_Shipments_HandlingBranchId_Status] ON dbo.[Shipments] ([HandlingBranchId], [Status]);');

-- Tracking events: who recorded the event and at which branch (staff audit trail, never public) -------
IF COL_LENGTH(N'dbo.TrackingEvents', N'RecordedByUserId') IS NULL
    ALTER TABLE dbo.[TrackingEvents] ADD [RecordedByUserId] nvarchar(450) NULL;
IF COL_LENGTH(N'dbo.TrackingEvents', N'BranchId') IS NULL
    ALTER TABLE dbo.[TrackingEvents] ADD [BranchId] uniqueidentifier NULL;
IF OBJECT_ID(N'dbo.FK_TrackingEvents_Branches_BranchId', N'F') IS NULL
    EXEC (N'ALTER TABLE dbo.[TrackingEvents] ADD CONSTRAINT [FK_TrackingEvents_Branches_BranchId] FOREIGN KEY ([BranchId]) REFERENCES dbo.[Branches] ([Id]);');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_TrackingEvents_BranchId' AND object_id = OBJECT_ID(N'dbo.TrackingEvents'))
    EXEC (N'CREATE INDEX [IX_TrackingEvents_BranchId] ON dbo.[TrackingEvents] ([BranchId]);');

-- Proof of delivery: relationship, delivery code and COD confirmation ---------------------------------
IF COL_LENGTH(N'dbo.ProofsOfDelivery', N'Relationship') IS NULL
    ALTER TABLE dbo.[ProofsOfDelivery] ADD [Relationship] nvarchar(20) NULL;
IF COL_LENGTH(N'dbo.ProofsOfDelivery', N'OtpVerified') IS NULL
    ALTER TABLE dbo.[ProofsOfDelivery] ADD [OtpVerified] bit NOT NULL CONSTRAINT [DF_ProofsOfDelivery_OtpVerified] DEFAULT (0);
IF COL_LENGTH(N'dbo.ProofsOfDelivery', N'CodCollected') IS NULL
    ALTER TABLE dbo.[ProofsOfDelivery] ADD [CodCollected] decimal(18,2) NULL;

-- Document numbers (dispatch manifests MF-yyyyMMdd-NNN) -------------------------------------------------
IF OBJECT_ID(N'dbo.DocumentSequences', N'U') IS NULL
    CREATE TABLE dbo.[DocumentSequences] (
        [Key] varchar(40) NOT NULL,
        [LastValue] bigint NOT NULL,
        CONSTRAINT [PK_DocumentSequences] PRIMARY KEY ([Key])
    );

-- Pickup attempts ---------------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.PickupAttempts', N'U') IS NULL
    CREATE TABLE dbo.[PickupAttempts] (
        [Id] uniqueidentifier NOT NULL,
        [ShipmentId] uniqueidentifier NOT NULL,
        [Number] int NOT NULL,
        [StaffUserId] nvarchar(450) NULL,
        [AttemptedUtc] datetime2 NOT NULL,
        [Outcome] nvarchar(16) NOT NULL,
        [FailureReason] nvarchar(32) NULL,
        [Note] nvarchar(500) NULL,
        CONSTRAINT [PK_PickupAttempts] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_PickupAttempts_AspNetUsers_StaffUserId] FOREIGN KEY ([StaffUserId]) REFERENCES dbo.[AspNetUsers] ([Id]),
        CONSTRAINT [FK_PickupAttempts_Shipments_ShipmentId] FOREIGN KEY ([ShipmentId]) REFERENCES dbo.[Shipments] ([Id])
    );
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PickupAttempts_ShipmentId_Number' AND object_id = OBJECT_ID(N'dbo.PickupAttempts'))
    CREATE UNIQUE INDEX [IX_PickupAttempts_ShipmentId_Number] ON dbo.[PickupAttempts] ([ShipmentId], [Number]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_PickupAttempts_StaffUserId' AND object_id = OBJECT_ID(N'dbo.PickupAttempts'))
    CREATE INDEX [IX_PickupAttempts_StaffUserId] ON dbo.[PickupAttempts] ([StaffUserId]);

-- Delivery attempts (with hashed delivery codes) --------------------------------------------------------
IF OBJECT_ID(N'dbo.DeliveryAttempts', N'U') IS NULL
    CREATE TABLE dbo.[DeliveryAttempts] (
        [Id] uniqueidentifier NOT NULL,
        [ShipmentId] uniqueidentifier NOT NULL,
        [Number] int NOT NULL,
        [AgentUserId] nvarchar(450) NULL,
        [StartedUtc] datetime2 NOT NULL,
        [CompletedUtc] datetime2 NULL,
        [Outcome] nvarchar(16) NOT NULL,
        [FailureReason] nvarchar(32) NULL,
        [Note] nvarchar(500) NULL,
        [NextAttemptDate] date NULL,
        [OtpHash] varchar(128) NULL,
        [OtpIssuedUtc] datetime2 NULL,
        [OtpExpiresUtc] datetime2 NULL,
        [OtpSendCount] int NOT NULL,
        [OtpFailedChecks] int NOT NULL,
        [OtpVerifiedUtc] datetime2 NULL,
        CONSTRAINT [PK_DeliveryAttempts] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_DeliveryAttempts_AspNetUsers_AgentUserId] FOREIGN KEY ([AgentUserId]) REFERENCES dbo.[AspNetUsers] ([Id]),
        CONSTRAINT [FK_DeliveryAttempts_Shipments_ShipmentId] FOREIGN KEY ([ShipmentId]) REFERENCES dbo.[Shipments] ([Id])
    );
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_DeliveryAttempts_ShipmentId_Number' AND object_id = OBJECT_ID(N'dbo.DeliveryAttempts'))
    CREATE UNIQUE INDEX [IX_DeliveryAttempts_ShipmentId_Number] ON dbo.[DeliveryAttempts] ([ShipmentId], [Number]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_DeliveryAttempts_OpenPerShipment' AND object_id = OBJECT_ID(N'dbo.DeliveryAttempts'))
    CREATE UNIQUE INDEX [UX_DeliveryAttempts_OpenPerShipment] ON dbo.[DeliveryAttempts] ([ShipmentId]) WHERE [Outcome] = 'Pending';
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_DeliveryAttempts_AgentUserId_StartedUtc' AND object_id = OBJECT_ID(N'dbo.DeliveryAttempts'))
    CREATE INDEX [IX_DeliveryAttempts_AgentUserId_StartedUtc] ON dbo.[DeliveryAttempts] ([AgentUserId], [StartedUtc]);

-- Dispatch manifests --------------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.DispatchManifests', N'U') IS NULL
    CREATE TABLE dbo.[DispatchManifests] (
        [Id] uniqueidentifier NOT NULL,
        [Number] nvarchar(30) NOT NULL,
        [OriginBranchId] uniqueidentifier NOT NULL,
        [DestinationBranchId] uniqueidentifier NOT NULL,
        [Status] nvarchar(16) NOT NULL,
        [VehicleNumber] nvarchar(20) NULL,
        [DriverName] nvarchar(120) NULL,
        [Notes] nvarchar(500) NULL,
        [CreatedByUserId] nvarchar(450) NOT NULL,
        [CreatedUtc] datetime2 NOT NULL,
        [DispatchedUtc] datetime2 NULL,
        [DispatchedByUserId] nvarchar(450) NULL,
        [ClosedUtc] datetime2 NULL,
        [ClosedByUserId] nvarchar(450) NULL,
        [RowVersion] rowversion NOT NULL,
        CONSTRAINT [PK_DispatchManifests] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_DispatchManifests_Branches_DestinationBranchId] FOREIGN KEY ([DestinationBranchId]) REFERENCES dbo.[Branches] ([Id]),
        CONSTRAINT [FK_DispatchManifests_Branches_OriginBranchId] FOREIGN KEY ([OriginBranchId]) REFERENCES dbo.[Branches] ([Id])
    );
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_DispatchManifests_Number' AND object_id = OBJECT_ID(N'dbo.DispatchManifests'))
    CREATE UNIQUE INDEX [IX_DispatchManifests_Number] ON dbo.[DispatchManifests] ([Number]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_DispatchManifests_OriginBranchId_Status' AND object_id = OBJECT_ID(N'dbo.DispatchManifests'))
    CREATE INDEX [IX_DispatchManifests_OriginBranchId_Status] ON dbo.[DispatchManifests] ([OriginBranchId], [Status]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_DispatchManifests_DestinationBranchId_Status' AND object_id = OBJECT_ID(N'dbo.DispatchManifests'))
    CREATE INDEX [IX_DispatchManifests_DestinationBranchId_Status] ON dbo.[DispatchManifests] ([DestinationBranchId], [Status]);

IF OBJECT_ID(N'dbo.DispatchManifestItems', N'U') IS NULL
    CREATE TABLE dbo.[DispatchManifestItems] (
        [Id] uniqueidentifier NOT NULL,
        [ManifestId] uniqueidentifier NOT NULL,
        [ShipmentId] uniqueidentifier NOT NULL,
        [Status] nvarchar(16) NOT NULL,
        [LoadedUtc] datetime2 NOT NULL,
        [ReceivedUtc] datetime2 NULL,
        [ReceivedByUserId] nvarchar(450) NULL,
        CONSTRAINT [PK_DispatchManifestItems] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_DispatchManifestItems_DispatchManifests_ManifestId] FOREIGN KEY ([ManifestId]) REFERENCES dbo.[DispatchManifests] ([Id]) ON DELETE CASCADE,
        CONSTRAINT [FK_DispatchManifestItems_Shipments_ShipmentId] FOREIGN KEY ([ShipmentId]) REFERENCES dbo.[Shipments] ([Id])
    );
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_DispatchManifestItems_ManifestId_ShipmentId' AND object_id = OBJECT_ID(N'dbo.DispatchManifestItems'))
    CREATE UNIQUE INDEX [IX_DispatchManifestItems_ManifestId_ShipmentId] ON dbo.[DispatchManifestItems] ([ManifestId], [ShipmentId]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_DispatchManifestItems_LoadedShipment' AND object_id = OBJECT_ID(N'dbo.DispatchManifestItems'))
    CREATE UNIQUE INDEX [UX_DispatchManifestItems_LoadedShipment] ON dbo.[DispatchManifestItems] ([ShipmentId]) WHERE [Status] = 'Loaded';

-- Proof-of-delivery files (bytes live in private storage; only metadata here) ------------------------
IF OBJECT_ID(N'dbo.ProofOfDeliveryFiles', N'U') IS NULL
    CREATE TABLE dbo.[ProofOfDeliveryFiles] (
        [Id] uniqueidentifier NOT NULL,
        [ShipmentId] uniqueidentifier NOT NULL,
        [Kind] nvarchar(16) NOT NULL,
        [StorageKey] varchar(200) NOT NULL,
        [ContentType] varchar(50) NOT NULL,
        [SizeBytes] bigint NOT NULL,
        [Width] int NOT NULL,
        [Height] int NOT NULL,
        [UploadedByUserId] nvarchar(450) NOT NULL,
        [UploadedUtc] datetime2 NOT NULL,
        [ProofOfDeliveryId] uniqueidentifier NULL,
        [AttachedUtc] datetime2 NULL,
        CONSTRAINT [PK_ProofOfDeliveryFiles] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_ProofOfDeliveryFiles_AspNetUsers_UploadedByUserId] FOREIGN KEY ([UploadedByUserId]) REFERENCES dbo.[AspNetUsers] ([Id]),
        CONSTRAINT [FK_ProofOfDeliveryFiles_ProofsOfDelivery_ProofOfDeliveryId] FOREIGN KEY ([ProofOfDeliveryId]) REFERENCES dbo.[ProofsOfDelivery] ([Id]),
        CONSTRAINT [FK_ProofOfDeliveryFiles_Shipments_ShipmentId] FOREIGN KEY ([ShipmentId]) REFERENCES dbo.[Shipments] ([Id])
    );
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ProofOfDeliveryFiles_StorageKey' AND object_id = OBJECT_ID(N'dbo.ProofOfDeliveryFiles'))
    CREATE UNIQUE INDEX [IX_ProofOfDeliveryFiles_StorageKey] ON dbo.[ProofOfDeliveryFiles] ([StorageKey]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ProofOfDeliveryFiles_ShipmentId_ProofOfDeliveryId' AND object_id = OBJECT_ID(N'dbo.ProofOfDeliveryFiles'))
    CREATE INDEX [IX_ProofOfDeliveryFiles_ShipmentId_ProofOfDeliveryId] ON dbo.[ProofOfDeliveryFiles] ([ShipmentId], [ProofOfDeliveryId]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ProofOfDeliveryFiles_ProofOfDeliveryId' AND object_id = OBJECT_ID(N'dbo.ProofOfDeliveryFiles'))
    CREATE INDEX [IX_ProofOfDeliveryFiles_ProofOfDeliveryId] ON dbo.[ProofOfDeliveryFiles] ([ProofOfDeliveryId]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ProofOfDeliveryFiles_Staged' AND object_id = OBJECT_ID(N'dbo.ProofOfDeliveryFiles'))
    CREATE INDEX [IX_ProofOfDeliveryFiles_Staged] ON dbo.[ProofOfDeliveryFiles] ([UploadedUtc]) WHERE [ProofOfDeliveryId] IS NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ProofOfDeliveryFiles_UploadedByUserId' AND object_id = OBJECT_ID(N'dbo.ProofOfDeliveryFiles'))
    CREATE INDEX [IX_ProofOfDeliveryFiles_UploadedByUserId] ON dbo.[ProofOfDeliveryFiles] ([UploadedByUserId]);

COMMIT TRANSACTION;
GO

PRINT 'Phase 6 schema upgrade complete.';
