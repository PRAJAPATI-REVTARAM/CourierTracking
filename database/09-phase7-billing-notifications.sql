/*
  Phase 7 — billing and notifications: billing settings, rate cards, shipment charges, invoices with payments, refunds
  and adjustments, cash-on-delivery reconciliation, notification templates, the notification outbox, send attempts and
  opt-outs.

  Run once against an existing CourierTracking database after 08-phase6-delivery-operations.sql
  (back it up and stop both apps first). Idempotent: every column, table, index and seed row is added only if missing,
  so running it twice is safe. New Development databases created by EnsureCreated already contain all of this.

  Existing data:
  - Billing settings start with every rate at 0 and no company details. An administrator sets the tax rate, surcharges
    and the company's invoice details under Settings, Billing before invoices can be issued.
  - Existing shipments have no charges (unpriced). New bookings are priced from the rate cards; an existing shipment can
    be priced from its charges panel (Reprice) once rate cards exist.
  - Cash already recorded on proofs of delivery becomes COD collections in status Collected (with the agent), so it can
    be handed in and paid out through the new COD screen.
  - Shipments that are already late are marked as notified, so switching notifications on does not send a "running late"
    message for every old shipment.
  - The default message templates are inserted (common ones active). Nothing is sent until a provider is configured
    (Notifications:Email and Notifications:Sms in the API settings).
*/
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;       -- required for the filtered indexes below
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;

-- Shipments: one "running late" message per shipment ----------------------------------------------------
IF COL_LENGTH(N'dbo.Shipments', N'DelayNotifiedUtc') IS NULL
BEGIN
    ALTER TABLE dbo.[Shipments] ADD [DelayNotifiedUtc] datetime2 NULL;
    EXEC (N'UPDATE dbo.[Shipments] SET [DelayNotifiedUtc] = SYSUTCDATETIME()
            WHERE [ExpectedDeliveryDate] < CAST(SYSUTCDATETIME() AS date) AND [Status] NOT IN (N''Delivered'', N''Cancelled'', N''Returned'');');
END

-- Tables ------------------------------------------------------------------------------------------------
IF OBJECT_ID(N'dbo.RateCards', N'U') IS NULL
    CREATE TABLE dbo.[RateCards] (
        [Id] uniqueidentifier NOT NULL,
        [ServiceType] nvarchar(20) NOT NULL,
        [Zone] nvarchar(20) NOT NULL,
        [BaseWeightKg] decimal(10,3) NOT NULL,
        [BasePrice] decimal(18,2) NOT NULL,
        [AdditionalWeightStepKg] decimal(10,3) NOT NULL,
        [AdditionalStepPrice] decimal(18,2) NOT NULL,
        [MinimumCharge] decimal(18,2) NOT NULL,
        [IsActive] bit NOT NULL,
        [UpdatedUtc] datetime2 NOT NULL,
        [UpdatedByUserId] nvarchar(450) NULL,
        [RowVersion] rowversion NOT NULL,
        CONSTRAINT [PK_RateCards] PRIMARY KEY ([Id])
    );

IF OBJECT_ID(N'dbo.BillingSettings', N'U') IS NULL
    CREATE TABLE dbo.[BillingSettings] (
        [Id] int NOT NULL,
        [FuelSurchargePercent] decimal(6,3) NOT NULL,
        [CodFeePercent] decimal(6,3) NOT NULL,
        [CodMinimumFee] decimal(18,2) NOT NULL,
        [TaxName] nvarchar(20) NOT NULL,
        [TaxRatePercent] decimal(6,3) NOT NULL,
        [SplitIntraStateTax] bit NOT NULL,
        [SellerName] nvarchar(160) NOT NULL,
        [SellerTaxId] nvarchar(20) NULL,
        [SellerAddress] nvarchar(300) NULL,
        [SellerStateId] uniqueidentifier NULL,
        [SellerStateName] nvarchar(120) NULL,
        [PaymentTermsDays] int NOT NULL,
        [InvoiceFooter] nvarchar(300) NULL,
        [UpdatedUtc] datetime2 NOT NULL,
        [UpdatedByUserId] nvarchar(450) NULL,
        [RowVersion] rowversion NOT NULL,
        CONSTRAINT [PK_BillingSettings] PRIMARY KEY ([Id]),
        CONSTRAINT [CK_BillingSettings_Singleton] CHECK ([Id] = 1),
        CONSTRAINT [FK_BillingSettings_States_SellerStateId] FOREIGN KEY ([SellerStateId]) REFERENCES dbo.[States] ([Id])
    );

IF OBJECT_ID(N'dbo.Invoices', N'U') IS NULL
    CREATE TABLE dbo.[Invoices] (
        [Id] uniqueidentifier NOT NULL,
        [Number] varchar(30) NOT NULL,
        [BranchId] uniqueidentifier NOT NULL,
        [IssuedUtc] datetime2 NOT NULL,
        [IssueDate] date NOT NULL,
        [DueDate] date NOT NULL,
        [BillToParty] nvarchar(16) NOT NULL,
        [IntraState] bit NOT NULL,
        [TaxName] nvarchar(20) NOT NULL,
        [SellerName] nvarchar(160) NOT NULL,
        [SellerTaxId] nvarchar(20) NULL,
        [SellerAddress] nvarchar(300) NULL,
        [SellerStateName] nvarchar(120) NULL,
        [TaxableAmount] decimal(18,2) NOT NULL,
        [Cgst] decimal(18,2) NOT NULL,
        [Sgst] decimal(18,2) NOT NULL,
        [Igst] decimal(18,2) NOT NULL,
        [Total] decimal(18,2) NOT NULL,
        [AmountPaid] decimal(18,2) NOT NULL,
        [AmountRefunded] decimal(18,2) NOT NULL,
        [AmountAdjusted] decimal(18,2) NOT NULL,
        [Status] nvarchar(16) NOT NULL,
        [Notes] nvarchar(500) NULL,
        [CreatedByUserId] nvarchar(450) NOT NULL,
        [VoidReason] nvarchar(500) NULL,
        [VoidedUtc] datetime2 NULL,
        [VoidedByUserId] nvarchar(450) NULL,
        [RowVersion] rowversion NOT NULL,
        [BillToAddress] nvarchar(500) NULL,
        [BillToCompany] nvarchar(160) NULL,
        [BillToEmail] nvarchar(256) NULL,
        [BillToMobile] nvarchar(20) NULL,
        [BillToName] nvarchar(160) NOT NULL,
        [BillToStateName] nvarchar(120) NULL,
        [BillToTaxId] nvarchar(20) NULL,
        CONSTRAINT [PK_Invoices] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_Invoices_Branches_BranchId] FOREIGN KEY ([BranchId]) REFERENCES dbo.[Branches] ([Id])
    );

IF OBJECT_ID(N'dbo.ShipmentCharges', N'U') IS NULL
    CREATE TABLE dbo.[ShipmentCharges] (
        [ShipmentId] uniqueidentifier NOT NULL,
        [Zone] nvarchar(20) NOT NULL,
        [ServiceType] nvarchar(20) NOT NULL,
        [ChargeableWeightKg] decimal(10,3) NOT NULL,
        [RateCardId] uniqueidentifier NULL,
        [Freight] decimal(18,2) NOT NULL,
        [FuelSurchargePercent] decimal(6,3) NOT NULL,
        [FuelSurcharge] decimal(18,2) NOT NULL,
        [CodFee] decimal(18,2) NOT NULL,
        [AdditionalCharges] decimal(18,2) NOT NULL,
        [AdditionalChargesNote] nvarchar(200) NULL,
        [Discount] decimal(18,2) NOT NULL,
        [DiscountReason] nvarchar(200) NULL,
        [TaxableAmount] decimal(18,2) NOT NULL,
        [TaxRatePercent] decimal(6,3) NOT NULL,
        [Cgst] decimal(18,2) NOT NULL,
        [Sgst] decimal(18,2) NOT NULL,
        [Igst] decimal(18,2) NOT NULL,
        [Total] decimal(18,2) NOT NULL,
        [CalculatedUtc] datetime2 NOT NULL,
        [AdjustedByUserId] nvarchar(450) NULL,
        [AdjustedUtc] datetime2 NULL,
        [InvoiceId] uniqueidentifier NULL,
        [RowVersion] rowversion NOT NULL,
        CONSTRAINT [PK_ShipmentCharges] PRIMARY KEY ([ShipmentId]),
        CONSTRAINT [FK_ShipmentCharges_Invoices_InvoiceId] FOREIGN KEY ([InvoiceId]) REFERENCES dbo.[Invoices] ([Id]),
        CONSTRAINT [FK_ShipmentCharges_RateCards_RateCardId] FOREIGN KEY ([RateCardId]) REFERENCES dbo.[RateCards] ([Id]),
        CONSTRAINT [FK_ShipmentCharges_Shipments_ShipmentId] FOREIGN KEY ([ShipmentId]) REFERENCES dbo.[Shipments] ([Id])
    );

IF OBJECT_ID(N'dbo.InvoiceItems', N'U') IS NULL
    CREATE TABLE dbo.[InvoiceItems] (
        [Id] uniqueidentifier NOT NULL,
        [InvoiceId] uniqueidentifier NOT NULL,
        [ShipmentId] uniqueidentifier NOT NULL,
        [TrackingNumber] nvarchar(32) NOT NULL,
        [Description] nvarchar(300) NOT NULL,
        [Freight] decimal(18,2) NOT NULL,
        [FuelSurcharge] decimal(18,2) NOT NULL,
        [CodFee] decimal(18,2) NOT NULL,
        [AdditionalCharges] decimal(18,2) NOT NULL,
        [Discount] decimal(18,2) NOT NULL,
        [TaxableAmount] decimal(18,2) NOT NULL,
        [TaxRatePercent] decimal(6,3) NOT NULL,
        [Cgst] decimal(18,2) NOT NULL,
        [Sgst] decimal(18,2) NOT NULL,
        [Igst] decimal(18,2) NOT NULL,
        [Total] decimal(18,2) NOT NULL,
        [IsActive] bit NOT NULL,
        CONSTRAINT [PK_InvoiceItems] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_InvoiceItems_Invoices_InvoiceId] FOREIGN KEY ([InvoiceId]) REFERENCES dbo.[Invoices] ([Id]),
        CONSTRAINT [FK_InvoiceItems_Shipments_ShipmentId] FOREIGN KEY ([ShipmentId]) REFERENCES dbo.[Shipments] ([Id])
    );

IF OBJECT_ID(N'dbo.InvoicePayments', N'U') IS NULL
    CREATE TABLE dbo.[InvoicePayments] (
        [Id] uniqueidentifier NOT NULL,
        [InvoiceId] uniqueidentifier NOT NULL,
        [Kind] nvarchar(16) NOT NULL,
        [Method] nvarchar(16) NULL,
        [Amount] decimal(18,2) NOT NULL,
        [Reference] nvarchar(100) NULL,
        [ReceivedOn] date NOT NULL,
        [Notes] nvarchar(300) NULL,
        [IdempotencyKey] uniqueidentifier NOT NULL,
        [RecordedByUserId] nvarchar(450) NOT NULL,
        [RecordedUtc] datetime2 NOT NULL,
        CONSTRAINT [PK_InvoicePayments] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_InvoicePayments_Invoices_InvoiceId] FOREIGN KEY ([InvoiceId]) REFERENCES dbo.[Invoices] ([Id])
    );

IF OBJECT_ID(N'dbo.CodCollections', N'U') IS NULL
    CREATE TABLE dbo.[CodCollections] (
        [Id] uniqueidentifier NOT NULL,
        [ShipmentId] uniqueidentifier NOT NULL,
        [Amount] decimal(18,2) NOT NULL,
        [CollectedUtc] datetime2 NOT NULL,
        [CollectedByUserId] nvarchar(450) NULL,
        [BranchId] uniqueidentifier NULL,
        [Status] nvarchar(16) NOT NULL,
        [DepositedUtc] datetime2 NULL,
        [DepositedByUserId] nvarchar(450) NULL,
        [RemittedUtc] datetime2 NULL,
        [RemittedByUserId] nvarchar(450) NULL,
        [RemittanceReference] nvarchar(100) NULL,
        [RowVersion] rowversion NOT NULL,
        CONSTRAINT [PK_CodCollections] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_CodCollections_Branches_BranchId] FOREIGN KEY ([BranchId]) REFERENCES dbo.[Branches] ([Id]),
        CONSTRAINT [FK_CodCollections_Shipments_ShipmentId] FOREIGN KEY ([ShipmentId]) REFERENCES dbo.[Shipments] ([Id])
    );

IF OBJECT_ID(N'dbo.NotificationTemplates', N'U') IS NULL
    CREATE TABLE dbo.[NotificationTemplates] (
        [Id] uniqueidentifier NOT NULL,
        [Event] nvarchar(32) NOT NULL,
        [Channel] nvarchar(10) NOT NULL,
        [Audience] nvarchar(10) NOT NULL,
        [Subject] nvarchar(200) NULL,
        [Body] nvarchar(4000) NOT NULL,
        [IsActive] bit NOT NULL,
        [UpdatedUtc] datetime2 NOT NULL,
        [UpdatedByUserId] nvarchar(450) NULL,
        [RowVersion] rowversion NOT NULL,
        CONSTRAINT [PK_NotificationTemplates] PRIMARY KEY ([Id])
    );

IF OBJECT_ID(N'dbo.NotificationMessages', N'U') IS NULL
    CREATE TABLE dbo.[NotificationMessages] (
        [Id] uniqueidentifier NOT NULL,
        [ShipmentId] uniqueidentifier NOT NULL,
        [TrackingNumber] nvarchar(32) NOT NULL,
        [Event] nvarchar(32) NOT NULL,
        [Channel] nvarchar(10) NOT NULL,
        [Audience] nvarchar(10) NOT NULL,
        [Recipient] nvarchar(256) NOT NULL,
        [Status] nvarchar(16) NOT NULL,
        [Attempts] int NOT NULL,
        [CreatedUtc] datetime2 NOT NULL,
        [NextAttemptUtc] datetime2 NOT NULL,
        [LockedUntilUtc] datetime2 NULL,
        [LockToken] uniqueidentifier NULL,
        [Subject] nvarchar(200) NULL,
        [Body] nvarchar(4000) NULL,
        [LastError] nvarchar(500) NULL,
        [ProviderMessageId] nvarchar(100) NULL,
        [CompletedUtc] datetime2 NULL,
        CONSTRAINT [PK_NotificationMessages] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_NotificationMessages_Shipments_ShipmentId] FOREIGN KEY ([ShipmentId]) REFERENCES dbo.[Shipments] ([Id])
    );

IF OBJECT_ID(N'dbo.NotificationAttempts', N'U') IS NULL
    CREATE TABLE dbo.[NotificationAttempts] (
        [Id] bigint NOT NULL IDENTITY,
        [MessageId] uniqueidentifier NOT NULL,
        [Number] int NOT NULL,
        [Succeeded] bit NOT NULL,
        [Error] nvarchar(500) NULL,
        [ProviderMessageId] nvarchar(100) NULL,
        [DurationMs] int NOT NULL,
        [AttemptedUtc] datetime2 NOT NULL,
        CONSTRAINT [PK_NotificationAttempts] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_NotificationAttempts_NotificationMessages_MessageId] FOREIGN KEY ([MessageId]) REFERENCES dbo.[NotificationMessages] ([Id])
    );

IF OBJECT_ID(N'dbo.NotificationOptOuts', N'U') IS NULL
    CREATE TABLE dbo.[NotificationOptOuts] (
        [Id] uniqueidentifier NOT NULL,
        [Channel] nvarchar(10) NOT NULL,
        [Address] nvarchar(256) NOT NULL,
        [Reason] nvarchar(200) NULL,
        [CreatedUtc] datetime2 NOT NULL,
        [CreatedByUserId] nvarchar(450) NULL,
        CONSTRAINT [PK_NotificationOptOuts] PRIMARY KEY ([Id])
    );

-- Indexes -----------------------------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_BillingSettings_SellerStateId' AND object_id = OBJECT_ID(N'dbo.BillingSettings'))
    CREATE INDEX [IX_BillingSettings_SellerStateId] ON dbo.[BillingSettings] ([SellerStateId]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CodCollections_BranchId_Status' AND object_id = OBJECT_ID(N'dbo.CodCollections'))
    CREATE INDEX [IX_CodCollections_BranchId_Status] ON dbo.[CodCollections] ([BranchId], [Status]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_CodCollections_ShipmentId' AND object_id = OBJECT_ID(N'dbo.CodCollections'))
    CREATE UNIQUE INDEX [IX_CodCollections_ShipmentId] ON dbo.[CodCollections] ([ShipmentId]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_InvoiceItems_InvoiceId_ShipmentId' AND object_id = OBJECT_ID(N'dbo.InvoiceItems'))
    CREATE UNIQUE INDEX [IX_InvoiceItems_InvoiceId_ShipmentId] ON dbo.[InvoiceItems] ([InvoiceId], [ShipmentId]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'UX_InvoiceItems_ActiveShipment' AND object_id = OBJECT_ID(N'dbo.InvoiceItems'))
    CREATE UNIQUE INDEX [UX_InvoiceItems_ActiveShipment] ON dbo.[InvoiceItems] ([ShipmentId]) WHERE [IsActive] = 1;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_InvoicePayments_IdempotencyKey' AND object_id = OBJECT_ID(N'dbo.InvoicePayments'))
    CREATE UNIQUE INDEX [IX_InvoicePayments_IdempotencyKey] ON dbo.[InvoicePayments] ([IdempotencyKey]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_InvoicePayments_InvoiceId_RecordedUtc' AND object_id = OBJECT_ID(N'dbo.InvoicePayments'))
    CREATE INDEX [IX_InvoicePayments_InvoiceId_RecordedUtc] ON dbo.[InvoicePayments] ([InvoiceId], [RecordedUtc]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_InvoicePayments_ReceivedOn' AND object_id = OBJECT_ID(N'dbo.InvoicePayments'))
    CREATE INDEX [IX_InvoicePayments_ReceivedOn] ON dbo.[InvoicePayments] ([ReceivedOn]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Invoices_BranchId_IssueDate' AND object_id = OBJECT_ID(N'dbo.Invoices'))
    CREATE INDEX [IX_Invoices_BranchId_IssueDate] ON dbo.[Invoices] ([BranchId], [IssueDate]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Invoices_Number' AND object_id = OBJECT_ID(N'dbo.Invoices'))
    CREATE UNIQUE INDEX [IX_Invoices_Number] ON dbo.[Invoices] ([Number]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Invoices_Status_DueDate' AND object_id = OBJECT_ID(N'dbo.Invoices'))
    CREATE INDEX [IX_Invoices_Status_DueDate] ON dbo.[Invoices] ([Status], [DueDate]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_NotificationAttempts_MessageId_Number' AND object_id = OBJECT_ID(N'dbo.NotificationAttempts'))
    CREATE INDEX [IX_NotificationAttempts_MessageId_Number] ON dbo.[NotificationAttempts] ([MessageId], [Number]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_NotificationMessages_CreatedUtc' AND object_id = OBJECT_ID(N'dbo.NotificationMessages'))
    CREATE INDEX [IX_NotificationMessages_CreatedUtc] ON dbo.[NotificationMessages] ([CreatedUtc]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_NotificationMessages_Due' AND object_id = OBJECT_ID(N'dbo.NotificationMessages'))
    CREATE INDEX [IX_NotificationMessages_Due] ON dbo.[NotificationMessages] ([Status], [NextAttemptUtc]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_NotificationMessages_LockToken' AND object_id = OBJECT_ID(N'dbo.NotificationMessages'))
    CREATE INDEX [IX_NotificationMessages_LockToken] ON dbo.[NotificationMessages] ([LockToken]) WHERE [LockToken] IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_NotificationMessages_ShipmentId_Event' AND object_id = OBJECT_ID(N'dbo.NotificationMessages'))
    CREATE INDEX [IX_NotificationMessages_ShipmentId_Event] ON dbo.[NotificationMessages] ([ShipmentId], [Event]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_NotificationOptOuts_Channel_Address' AND object_id = OBJECT_ID(N'dbo.NotificationOptOuts'))
    CREATE UNIQUE INDEX [IX_NotificationOptOuts_Channel_Address] ON dbo.[NotificationOptOuts] ([Channel], [Address]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_NotificationTemplates_Event_Channel_Audience' AND object_id = OBJECT_ID(N'dbo.NotificationTemplates'))
    CREATE UNIQUE INDEX [IX_NotificationTemplates_Event_Channel_Audience] ON dbo.[NotificationTemplates] ([Event], [Channel], [Audience]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_RateCards_ServiceType_Zone' AND object_id = OBJECT_ID(N'dbo.RateCards'))
    CREATE UNIQUE INDEX [IX_RateCards_ServiceType_Zone] ON dbo.[RateCards] ([ServiceType], [Zone]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentCharges_InvoiceId' AND object_id = OBJECT_ID(N'dbo.ShipmentCharges'))
    CREATE INDEX [IX_ShipmentCharges_InvoiceId] ON dbo.[ShipmentCharges] ([InvoiceId]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentCharges_RateCardId' AND object_id = OBJECT_ID(N'dbo.ShipmentCharges'))
    CREATE INDEX [IX_ShipmentCharges_RateCardId] ON dbo.[ShipmentCharges] ([RateCardId]);

-- Seed data ---------------------------------------------------------------------------------------------
IF NOT EXISTS (SELECT 1 FROM dbo.[BillingSettings])
    INSERT INTO dbo.[BillingSettings] ([Id], [FuelSurchargePercent], [CodFeePercent], [CodMinimumFee], [TaxName], [TaxRatePercent], [SplitIntraStateTax],
                                       [SellerName], [PaymentTermsDays], [UpdatedUtc])
    VALUES (1, 0, 0, 0, N'Tax', 0, 0, N'', 0, SYSUTCDATETIME());

INSERT INTO dbo.[CodCollections] ([Id], [ShipmentId], [Amount], [CollectedUtc], [CollectedByUserId], [BranchId], [Status])
SELECT NEWID(), p.[ShipmentId], p.[CodCollected], p.[ReceivedUtc], p.[RecordedByUserId], s.[HandlingBranchId], N'Collected'
FROM dbo.[ProofsOfDelivery] p
JOIN dbo.[Shipments] s ON s.[Id] = p.[ShipmentId]
WHERE p.[CodCollected] > 0 AND NOT EXISTS (SELECT 1 FROM dbo.[CodCollections] c WHERE c.[ShipmentId] = p.[ShipmentId]);

INSERT INTO dbo.[NotificationTemplates] ([Id], [Event], [Channel], [Audience], [Subject], [Body], [IsActive], [UpdatedUtc])
SELECT NEWID(), t.[Event], t.[Channel], t.[Audience], t.[Subject], t.[Body], t.[IsActive], SYSUTCDATETIME()
FROM (VALUES
    (N'ShipmentBooked', N'Email', N'Sender', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has been booked.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 1),
    (N'ShipmentBooked', N'Email', N'Receiver', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has been booked.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 1),
    (N'ShipmentBooked', N'Sms', N'Sender', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has been booked. Track: {{TrackingUrl}}', 1),
    (N'ShipmentBooked', N'Sms', N'Receiver', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has been booked. Track: {{TrackingUrl}}', 1),
    (N'PickedUp', N'Email', N'Sender', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has been picked up.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 1),
    (N'PickedUp', N'Email', N'Receiver', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has been picked up.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 0),
    (N'PickedUp', N'Sms', N'Sender', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has been picked up. Track: {{TrackingUrl}}', 0),
    (N'PickedUp', N'Sms', N'Receiver', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has been picked up. Track: {{TrackingUrl}}', 0),
    (N'Dispatched', N'Email', N'Sender', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is on its way.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 0),
    (N'Dispatched', N'Email', N'Receiver', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is on its way.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 1),
    (N'Dispatched', N'Sms', N'Sender', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is on its way. Track: {{TrackingUrl}}', 0),
    (N'Dispatched', N'Sms', N'Receiver', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is on its way. Track: {{TrackingUrl}}', 0),
    (N'ArrivedAtDestination', N'Email', N'Sender', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has reached our {{DestinationCity}} hub.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 0),
    (N'ArrivedAtDestination', N'Email', N'Receiver', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has reached our {{DestinationCity}} hub.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 0),
    (N'ArrivedAtDestination', N'Sms', N'Sender', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has reached our {{DestinationCity}} hub. Track: {{TrackingUrl}}', 0),
    (N'ArrivedAtDestination', N'Sms', N'Receiver', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has reached our {{DestinationCity}} hub. Track: {{TrackingUrl}}', 0),
    (N'OutForDelivery', N'Email', N'Sender', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is out for delivery today.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 0),
    (N'OutForDelivery', N'Email', N'Receiver', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is out for delivery today.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 1),
    (N'OutForDelivery', N'Sms', N'Sender', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is out for delivery today. Track: {{TrackingUrl}}', 0),
    (N'OutForDelivery', N'Sms', N'Receiver', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is out for delivery today. Track: {{TrackingUrl}}', 1),
    (N'Delivered', N'Email', N'Sender', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has been delivered.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 1),
    (N'Delivered', N'Email', N'Receiver', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has been delivered.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 1),
    (N'Delivered', N'Sms', N'Sender', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has been delivered. Track: {{TrackingUrl}}', 1),
    (N'Delivered', N'Sms', N'Receiver', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} has been delivered. Track: {{TrackingUrl}}', 1),
    (N'DeliveryFailed', N'Email', N'Sender', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} could not be delivered today. We will try again.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 1),
    (N'DeliveryFailed', N'Email', N'Receiver', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} could not be delivered today. We will try again.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 0),
    (N'DeliveryFailed', N'Sms', N'Sender', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} could not be delivered today. We will try again. Track: {{TrackingUrl}}', 0),
    (N'DeliveryFailed', N'Sms', N'Receiver', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} could not be delivered today. We will try again. Track: {{TrackingUrl}}', 1),
    (N'Delayed', N'Email', N'Sender', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is running late. We are working to deliver it as soon as possible.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 1),
    (N'Delayed', N'Email', N'Receiver', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is running late. We are working to deliver it as soon as possible.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 1),
    (N'Delayed', N'Sms', N'Sender', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is running late. We are working to deliver it as soon as possible. Track: {{TrackingUrl}}', 0),
    (N'Delayed', N'Sms', N'Receiver', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is running late. We are working to deliver it as soon as possible. Track: {{TrackingUrl}}', 1),
    (N'ReturnInitiated', N'Email', N'Sender', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is being returned to the sender.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 1),
    (N'ReturnInitiated', N'Email', N'Receiver', N'Shipment {{TrackingNumber}}: {{Status}}', N'Hello {{RecipientName}},' + NCHAR(10) + N'' + NCHAR(10) + N'Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is being returned to the sender.' + NCHAR(10) + N'' + NCHAR(10) + N'Expected delivery: {{ExpectedDeliveryDate}}' + NCHAR(10) + N'Track it any time: {{TrackingUrl}}' + NCHAR(10) + N'' + NCHAR(10) + N'{{CompanyName}}' + NCHAR(10) + N'This is an automated message. Please do not reply.', 0),
    (N'ReturnInitiated', N'Sms', N'Sender', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is being returned to the sender. Track: {{TrackingUrl}}', 1),
    (N'ReturnInitiated', N'Sms', N'Receiver', NULL, N'{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} is being returned to the sender. Track: {{TrackingUrl}}', 0)
) AS t ([Event], [Channel], [Audience], [Subject], [Body], [IsActive])
WHERE NOT EXISTS (SELECT 1 FROM dbo.[NotificationTemplates] x WHERE x.[Event] = t.[Event] AND x.[Channel] = t.[Channel] AND x.[Audience] = t.[Audience]);

COMMIT TRANSACTION;
GO

PRINT 'Phase 7 schema upgrade complete.';
