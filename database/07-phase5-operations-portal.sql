/*
  Phase 5 — operations portal: full shipment details and branch profile fields.

  Run once against an existing CourierTracking database (back it up and stop both apps first).
  Idempotent: every column and index is added only if it is missing, so running it twice is safe.
  New Development databases created by EnsureCreated already contain these columns.

  Existing shipments keep their data. New required columns get neutral defaults (empty contact details,
  1 package, 0 kg, Prepaid, Standard, Surface); edit those shipments in the portal to complete them.
  Existing branches become type 'Branch'.
*/
SET XACT_ABORT ON;
BEGIN TRANSACTION;

-- Shipments: booking, contact, package and payment details --------------------------------------------
IF COL_LENGTH(N'dbo.Shipments', N'ShipmentType') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ShipmentType] nvarchar(20) NOT NULL CONSTRAINT [DF_Shipments_ShipmentType] DEFAULT (N'Parcel');
IF COL_LENGTH(N'dbo.Shipments', N'ServiceType') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ServiceType] nvarchar(20) NOT NULL CONSTRAINT [DF_Shipments_ServiceType] DEFAULT (N'Standard');
IF COL_LENGTH(N'dbo.Shipments', N'TransportMode') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [TransportMode] nvarchar(20) NOT NULL CONSTRAINT [DF_Shipments_TransportMode] DEFAULT (N'Surface');
IF COL_LENGTH(N'dbo.Shipments', N'ReferenceNumber') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ReferenceNumber] nvarchar(50) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'ExpectedDeliveryDate') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ExpectedDeliveryDate] date NULL;
IF COL_LENGTH(N'dbo.Shipments', N'SenderCompany') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [SenderCompany] nvarchar(160) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'SenderMobile') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [SenderMobile] nvarchar(20) NOT NULL CONSTRAINT [DF_Shipments_SenderMobile] DEFAULT (N'');
IF COL_LENGTH(N'dbo.Shipments', N'SenderEmail') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [SenderEmail] nvarchar(256) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'SenderAddressLine1') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [SenderAddressLine1] nvarchar(200) NOT NULL CONSTRAINT [DF_Shipments_SenderAddressLine1] DEFAULT (N'');
IF COL_LENGTH(N'dbo.Shipments', N'SenderAddressLine2') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [SenderAddressLine2] nvarchar(200) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'SenderPostalCode') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [SenderPostalCode] nvarchar(12) NOT NULL CONSTRAINT [DF_Shipments_SenderPostalCode] DEFAULT (N'');
IF COL_LENGTH(N'dbo.Shipments', N'ReceiverCompany') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ReceiverCompany] nvarchar(160) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'ReceiverMobile') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ReceiverMobile] nvarchar(20) NOT NULL CONSTRAINT [DF_Shipments_ReceiverMobile] DEFAULT (N'');
IF COL_LENGTH(N'dbo.Shipments', N'ReceiverEmail') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ReceiverEmail] nvarchar(256) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'ReceiverAddressLine1') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ReceiverAddressLine1] nvarchar(200) NOT NULL CONSTRAINT [DF_Shipments_ReceiverAddressLine1] DEFAULT (N'');
IF COL_LENGTH(N'dbo.Shipments', N'ReceiverAddressLine2') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ReceiverAddressLine2] nvarchar(200) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'ReceiverPostalCode') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ReceiverPostalCode] nvarchar(12) NOT NULL CONSTRAINT [DF_Shipments_ReceiverPostalCode] DEFAULT (N'');
IF COL_LENGTH(N'dbo.Shipments', N'PackageType') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [PackageType] nvarchar(20) NOT NULL CONSTRAINT [DF_Shipments_PackageType] DEFAULT (N'Box');
IF COL_LENGTH(N'dbo.Shipments', N'PackageDescription') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [PackageDescription] nvarchar(250) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'PackageCount') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [PackageCount] int NOT NULL CONSTRAINT [DF_Shipments_PackageCount] DEFAULT (1);
IF COL_LENGTH(N'dbo.Shipments', N'ActualWeightKg') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ActualWeightKg] decimal(10,3) NOT NULL CONSTRAINT [DF_Shipments_ActualWeightKg] DEFAULT (0);
IF COL_LENGTH(N'dbo.Shipments', N'LengthCm') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [LengthCm] decimal(8,2) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'WidthCm') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [WidthCm] decimal(8,2) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'HeightCm') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [HeightCm] decimal(8,2) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'VolumetricWeightKg') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [VolumetricWeightKg] decimal(10,3) NOT NULL CONSTRAINT [DF_Shipments_VolumetricWeightKg] DEFAULT (0);
IF COL_LENGTH(N'dbo.Shipments', N'ChargeableWeightKg') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [ChargeableWeightKg] decimal(10,3) NOT NULL CONSTRAINT [DF_Shipments_ChargeableWeightKg] DEFAULT (0);
IF COL_LENGTH(N'dbo.Shipments', N'DeclaredValue') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [DeclaredValue] decimal(18,2) NOT NULL CONSTRAINT [DF_Shipments_DeclaredValue] DEFAULT (0);
IF COL_LENGTH(N'dbo.Shipments', N'IsFragile') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [IsFragile] bit NOT NULL CONSTRAINT [DF_Shipments_IsFragile] DEFAULT (0);
IF COL_LENGTH(N'dbo.Shipments', N'SpecialInstructions') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [SpecialInstructions] nvarchar(500) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'PaymentMode') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [PaymentMode] nvarchar(20) NOT NULL CONSTRAINT [DF_Shipments_PaymentMode] DEFAULT (N'Prepaid');
IF COL_LENGTH(N'dbo.Shipments', N'CodAmount') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [CodAmount] decimal(18,2) NOT NULL CONSTRAINT [DF_Shipments_CodAmount] DEFAULT (0);
IF COL_LENGTH(N'dbo.Shipments', N'UpdatedUtc') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [UpdatedUtc] datetime2 NULL;
IF COL_LENGTH(N'dbo.Shipments', N'CancelledUtc') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [CancelledUtc] datetime2 NULL;
IF COL_LENGTH(N'dbo.Shipments', N'CancellationReason') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [CancellationReason] nvarchar(500) NULL;
IF COL_LENGTH(N'dbo.Shipments', N'CreatedByUserId') IS NULL
    ALTER TABLE dbo.[Shipments] ADD [CreatedByUserId] nvarchar(450) NULL;

-- Branches: profile ---------------------------------------------------------------------------------
IF COL_LENGTH(N'dbo.Branches', N'Type') IS NULL
    ALTER TABLE dbo.[Branches] ADD [Type] nvarchar(20) NOT NULL CONSTRAINT [DF_Branches_Type] DEFAULT (N'Branch');
IF COL_LENGTH(N'dbo.Branches', N'PostalCode') IS NULL
    ALTER TABLE dbo.[Branches] ADD [PostalCode] nvarchar(12) NULL;
IF COL_LENGTH(N'dbo.Branches', N'ContactNumber') IS NULL
    ALTER TABLE dbo.[Branches] ADD [ContactNumber] nvarchar(20) NULL;
IF COL_LENGTH(N'dbo.Branches', N'OperatingHours') IS NULL
    ALTER TABLE dbo.[Branches] ADD [OperatingHours] nvarchar(100) NULL;
IF COL_LENGTH(N'dbo.Branches', N'UpdatedUtc') IS NULL
    ALTER TABLE dbo.[Branches] ADD [UpdatedUtc] datetime2 NULL;

COMMIT TRANSACTION;
GO

-- Indexes for the operations list (newest first), delay alerts and dashboard periods -------------------
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Shipments_BookedUtc' AND object_id = OBJECT_ID(N'dbo.Shipments'))
    CREATE INDEX [IX_Shipments_BookedUtc] ON dbo.[Shipments] ([BookedUtc]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Shipments_Status_ExpectedDeliveryDate' AND object_id = OBJECT_ID(N'dbo.Shipments'))
    CREATE INDEX [IX_Shipments_Status_ExpectedDeliveryDate] ON dbo.[Shipments] ([Status], [ExpectedDeliveryDate]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Shipments_DeliveredUtc' AND object_id = OBJECT_ID(N'dbo.Shipments'))
    CREATE INDEX [IX_Shipments_DeliveredUtc] ON dbo.[Shipments] ([DeliveredUtc]);
GO

PRINT 'Phase 5 schema upgrade complete.';
