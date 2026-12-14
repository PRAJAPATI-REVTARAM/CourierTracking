/*
    06 — TrackingSequences.Year IDENTITY fix (Phase 4)

    Problem: EF Core's convention made the int primary key TrackingSequences.Year an IDENTITY column.
    Inserting the first tracking-number counter of a year (explicit Year value) then fails with
    SQL error 544 "Cannot insert explicit value for identity column", so the first shipment booked
    in a new calendar year — and the Development seed on an empty database — fail.

    Fix: rebuild the table without IDENTITY, preserving every row. SQL Server cannot drop the
    IDENTITY property in place. The script is idempotent: it does nothing when the column is
    already a plain int.

    Run once against CourierTrackingDb after taking a backup. Stop the API/Web while it runs so
    no shipment is booked mid-rebuild.
*/
SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF EXISTS (SELECT 1 FROM sys.columns
           WHERE object_id = OBJECT_ID(N'dbo.TrackingSequences') AND name = N'Year' AND is_identity = 1)
BEGIN
    CREATE TABLE dbo.TrackingSequences_Rebuild
    (
        [Year]    int    NOT NULL,
        LastValue bigint NOT NULL,
        CONSTRAINT PK_TrackingSequences_Rebuild PRIMARY KEY CLUSTERED ([Year])
    );

    INSERT INTO dbo.TrackingSequences_Rebuild ([Year], LastValue)
    SELECT [Year], LastValue FROM dbo.TrackingSequences WITH (TABLOCKX, HOLDLOCK);

    DROP TABLE dbo.TrackingSequences;
    EXEC sp_rename N'dbo.TrackingSequences_Rebuild', N'TrackingSequences';
    EXEC sp_rename N'dbo.PK_TrackingSequences_Rebuild', N'PK_TrackingSequences', N'OBJECT';

    PRINT 'TrackingSequences rebuilt without IDENTITY.';
END
ELSE
    PRINT 'TrackingSequences.Year is not an IDENTITY column. No change required.';

COMMIT TRANSACTION;
