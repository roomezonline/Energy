/* ============================================================================
   reset-operational-data.sql
   ----------------------------------------------------------------------------
   صفر کردن داده‌های عملیاتی/محاسباتی و شروع تازه، بدون آسیب به داده‌های پایه.

   نگه داشته می‌شود (تعریف‌ها و پیکربندی معتبر):
     Centers, Cities, Provinces, Regions, Devices (تعریف دستگاه),
     DeviceConfigs, DeviceGroups, Users, UserCenters,
     Tariffs, TariffRates, TariffOverrides, TieredRates,
     ConsumerTypes, ConsumerTypeTieredRates, ConsumerTypeYearlyConfigs,
     YearlyBaseRates, NewsArticles, SliderImages

   پاک می‌شود (مشتق از داده‌های نامعتبر):
     EnergySnapshots, EnergyConsumptions, EnergyChainAnchors,
     EnergySnapshotRetentionRoots (اگر وجود داشته باشد),
     AlarmLogs, PhaseReadings,
     Invoices, InvoiceDetails, InvoiceRecords, InvoiceRecordDetails,
     TariffSnapshots, CalibrationLogs, DeviceCalibrationAudits,
     CenterRankings, SmartSuggestions

   همچنین:
     - شمارندهٔ شمارهٔ فاکتور به ۱ برمی‌گردد (شروع دوبارهٔ شماره‌گذاری)،
     - کالیبراسیون همهٔ دستگاه‌ها باطل می‌شود تا با دادهٔ تازه دوباره تأیید شود،
     - LastSeenAt و پرچم‌های Reset پاک می‌شوند،
     - ایندکس‌های (DeviceId, Timestamp) یکتا می‌شوند تا شمارش دوباره در سطح
       دیتابیس غیرممکن باشد.

   توجه (زنجیرهٔ هش): حذف کامل EnergySnapshots زنجیرهٔ هش هر دستگاه را پاک می‌کند و
   تاریخچهٔ بعدی از صفر (PrevHash = NULL) شروع می‌شود. اگر می‌خواهید سابقهٔ قبلی قابل
   حسابرسی بماند، پیش از اجرا هش سر زنجیر را از صفحهٔ /integrity یا خروجی
   GET /api/v2/admin/energy/integrity بگیرید و بیرون از دیتابیس بایگانی/مهر کنید.

   توجه (اثر انگشت بیرونی): EnergyChainAnchors هم پاک می‌شود، چون مُهر روی سر زنجیری
   زده شده بود که دیگر وجود ندارد و نگه داشتنش فقط «ناسازگاری» دائمی تولید می‌کند.
   پیش از اجرا با «خروجی مهرشده» (GET /api/v2/admin/energy/anchors/export) مهرها را
   بیرون از این سرور بایگانی کنید؛ بعد از ریست، زنجیرهٔ تازه باید از نو مهر شود.

   توجه (ریشهٔ نگهداشت): EnergySnapshotRetentionRoots هم پاک می‌شود، چون مرزِ
   «تاریخچهٔ حذف‌شده» به ردیف‌هایی اشاره می‌کند که دیگر وجود ندارند. با پاک شدن
   همهٔ ردیف‌ها، زنجیرهٔ تازه از NULL شروع می‌شود و نیازی به ریشهٔ قبلی نیست.

   اجرا:
     sqlcmd -S <server> -d <db> -U <user> -P <pass> -C -b -i scripts/reset-operational-data.sql
   ============================================================================ */

SET NOCOUNT ON;
SET XACT_ABORT ON;

PRINT '========== BEFORE ==========';
SELECT 'EnergySnapshots'      AS TableName, COUNT_BIG(*) AS Rows FROM dbo.EnergySnapshots
UNION ALL SELECT 'EnergyConsumptions',   COUNT_BIG(*) FROM dbo.EnergyConsumptions
UNION ALL SELECT 'EnergyChainAnchors',   COUNT_BIG(*) FROM dbo.EnergyChainAnchors
UNION ALL SELECT 'AlarmLogs',            COUNT_BIG(*) FROM dbo.AlarmLogs
UNION ALL SELECT 'PhaseReadings',        COUNT_BIG(*) FROM dbo.PhaseReadings
UNION ALL SELECT 'Invoices',             COUNT_BIG(*) FROM dbo.Invoices
UNION ALL SELECT 'InvoiceDetails',       COUNT_BIG(*) FROM dbo.InvoiceDetails
UNION ALL SELECT 'InvoiceRecords',       COUNT_BIG(*) FROM dbo.InvoiceRecords
UNION ALL SELECT 'InvoiceRecordDetails', COUNT_BIG(*) FROM dbo.InvoiceRecordDetails
UNION ALL SELECT 'TariffSnapshots',      COUNT_BIG(*) FROM dbo.TariffSnapshots
UNION ALL SELECT 'CalibrationLogs',      COUNT_BIG(*) FROM dbo.CalibrationLogs
UNION ALL SELECT 'DeviceCalibrationAudits', COUNT_BIG(*) FROM dbo.DeviceCalibrationAudits
UNION ALL SELECT 'CenterRankings',       COUNT_BIG(*) FROM dbo.CenterRankings
UNION ALL SELECT 'SmartSuggestions',     COUNT_BIG(*) FROM dbo.SmartSuggestions
UNION ALL SELECT 'Devices (kept)',       COUNT_BIG(*) FROM dbo.Devices
UNION ALL SELECT 'Centers (kept)',       COUNT_BIG(*) FROM dbo.Centers
UNION ALL SELECT 'Tariffs (kept)',       COUNT_BIG(*) FROM dbo.Tariffs
UNION ALL SELECT 'ConsumerTypes (kept)', COUNT_BIG(*) FROM dbo.ConsumerTypes;

BEGIN TRY
    BEGIN TRANSACTION;

    /* ---------------------------------------------------------------
       1) پاک کردن داده‌های مشتق‌شده.
          TRUNCATE برای جدول‌های بزرگ (۱.۸ میلیون ردیف) استفاده می‌شود:
          کم‌ترین حجم لاگ را تولید می‌کند و در تراکنش هم امن است.
          هیچ‌کدام از این جدول‌ها parent یک FOREIGN KEY نیستند.
       --------------------------------------------------------------- */
    TRUNCATE TABLE dbo.InvoiceRecordDetails;
    TRUNCATE TABLE dbo.InvoiceRecords;
    TRUNCATE TABLE dbo.InvoiceDetails;
    TRUNCATE TABLE dbo.Invoices;
    TRUNCATE TABLE dbo.TariffSnapshots;

    TRUNCATE TABLE dbo.AlarmLogs;
    TRUNCATE TABLE dbo.EnergyConsumptions;
    TRUNCATE TABLE dbo.EnergySnapshots;
    TRUNCATE TABLE dbo.EnergyChainAnchors;
    IF EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID('dbo.EnergySnapshotRetentionRoots') AND type = 'U')
        TRUNCATE TABLE dbo.EnergySnapshotRetentionRoots;
    TRUNCATE TABLE dbo.PhaseReadings;

    TRUNCATE TABLE dbo.DeviceCalibrationAudits;
    TRUNCATE TABLE dbo.CalibrationLogs;
    TRUNCATE TABLE dbo.CenterRankings;
    TRUNCATE TABLE dbo.SmartSuggestions;

    /* ---------------------------------------------------------------
       2) شماره‌گذاری فاکتور از ۱ شروع شود
       --------------------------------------------------------------- */
    IF EXISTS (SELECT 1 FROM sys.sequences WHERE name = 'InvoiceNumberSeq')
        EXEC ('ALTER SEQUENCE dbo.InvoiceNumberSeq RESTART WITH 1');

    /* ---------------------------------------------------------------
       3) دستگاه‌ها: تعریف دست‌نخورده، وضعیت عملیاتی/کالیبراسیون صفر
       --------------------------------------------------------------- */
    UPDATE dbo.Devices
       SET LastSeenAt        = NULL,
           ResetPending      = 0,
           ResetRequestedAt  = NULL,
           IsCalibrated      = 0,
           CalibratedAt      = NULL,
           CalibrationNote   = NULL;

    /* ---------------------------------------------------------------
       4) تضمین یکتایی در سطح دیتابیس: هر (دستگاه، زمان) فقط یک بار.
          جدول‌ها خالی شده‌اند، بنابراین ساخت ایندکس یکتا امن است.
       --------------------------------------------------------------- */
    IF EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID('dbo.EnergySnapshots')
                 AND name = 'IX_EnergySnapshots_DeviceId_Timestamp')
        DROP INDEX IX_EnergySnapshots_DeviceId_Timestamp ON dbo.EnergySnapshots;

    CREATE UNIQUE NONCLUSTERED INDEX IX_EnergySnapshots_DeviceId_Timestamp
        ON dbo.EnergySnapshots (DeviceId, Timestamp)
        INCLUDE (EnergyA, EnergyB, EnergyC);

    IF EXISTS (SELECT 1 FROM sys.indexes
               WHERE object_id = OBJECT_ID('dbo.EnergyConsumptions')
                 AND name = 'IX_EnergyConsumptions_DeviceId_Timestamp')
        DROP INDEX IX_EnergyConsumptions_DeviceId_Timestamp ON dbo.EnergyConsumptions;

    CREATE UNIQUE NONCLUSTERED INDEX IX_EnergyConsumptions_DeviceId_Timestamp
        ON dbo.EnergyConsumptions (DeviceId, Timestamp)
        INCLUDE (DeltaA, DeltaB, DeltaC);

    COMMIT TRANSACTION;
    PRINT '========== RESET COMMITTED ==========';
END TRY
BEGIN CATCH
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    PRINT '========== RESET ROLLED BACK ==========';
    THROW;
END CATCH;

PRINT '========== AFTER ==========';
SELECT 'EnergySnapshots'      AS TableName, COUNT_BIG(*) AS Rows FROM dbo.EnergySnapshots
UNION ALL SELECT 'EnergyConsumptions',   COUNT_BIG(*) FROM dbo.EnergyConsumptions
UNION ALL SELECT 'EnergyChainAnchors',   COUNT_BIG(*) FROM dbo.EnergyChainAnchors
UNION ALL SELECT 'AlarmLogs',            COUNT_BIG(*) FROM dbo.AlarmLogs
UNION ALL SELECT 'Invoices',             COUNT_BIG(*) FROM dbo.Invoices
UNION ALL SELECT 'InvoiceRecords',       COUNT_BIG(*) FROM dbo.InvoiceRecords
UNION ALL SELECT 'Devices (kept)',       COUNT_BIG(*) FROM dbo.Devices
UNION ALL SELECT 'Devices calibrated',   COUNT_BIG(*) FROM dbo.Devices WHERE IsCalibrated = 1
UNION ALL SELECT 'Centers (kept)',       COUNT_BIG(*) FROM dbo.Centers
UNION ALL SELECT 'Tariffs (kept)',       COUNT_BIG(*) FROM dbo.Tariffs
UNION ALL SELECT 'ConsumerTypes (kept)', COUNT_BIG(*) FROM dbo.ConsumerTypes;

SELECT 'InvoiceNumberSeq next value' AS Info,
       CAST(current_value AS bigint) AS Value
FROM sys.sequences WHERE name = 'InvoiceNumberSeq';

SELECT 'Unique index check' AS Info,
       name AS IndexName,
       is_unique AS IsUnique
FROM sys.indexes
WHERE name IN ('IX_EnergySnapshots_DeviceId_Timestamp',
               'IX_EnergyConsumptions_DeviceId_Timestamp')
ORDER BY name;
