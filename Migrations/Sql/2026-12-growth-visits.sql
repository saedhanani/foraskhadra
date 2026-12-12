-- خطة النمو 0.1 (القياس): الزيارات والزوار الفريدون وصفحات الدخول — مقياس هدف 500 ألف زيارة شهريًا.
-- تنفيذ واحد، آمن للتكرار، بلا تغيير في البيانات الموجودة. ينفَّذ على قاعدة الإنتاج قبل نشر كود المرحلة 0.
-- بديل عن: dotnet ef database update (الهجرة 20261212151558_GrowthVisits)

-- زيارات بدأت من كل مصدر
IF COL_LENGTH('TrafficSourceDailyStats', 'Visits') IS NULL
    ALTER TABLE TrafficSourceDailyStats ADD Visits int NOT NULL CONSTRAINT DF_TrafficSourceDailyStats_Visits DEFAULT 0;

-- زيارات بدأت من كل صفحة (صفحة الدخول)
IF COL_LENGTH('PageViewDailyStats', 'Entries') IS NULL
    ALTER TABLE PageViewDailyStats ADD Entries int NOT NULL CONSTRAINT DF_PageViewDailyStats_Entries DEFAULT 0;

-- زيارات اليوم وزواره الفريدون (Sketch = خانات عدّ، لا عناوين ولا معرّفات)
IF OBJECT_ID('VisitorDailyStats', 'U') IS NULL
BEGIN
    CREATE TABLE VisitorDailyStats (
        Id int IDENTITY(1,1) NOT NULL CONSTRAINT PK_VisitorDailyStats PRIMARY KEY,
        [Day] date NOT NULL,
        Visits int NOT NULL,
        Visitors int NOT NULL,
        Sketch varbinary(4096) NOT NULL
    );
    CREATE UNIQUE INDEX IX_VisitorDailyStats_Day ON VisitorDailyStats ([Day]);
END

-- تسجيل الهجرة حتى لا يحاول EF تطبيقها مرة أخرى
IF NOT EXISTS (SELECT 1 FROM __EFMigrationsHistory WHERE MigrationId = '20261212151558_GrowthVisits')
    INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion)
    VALUES ('20261212151558_GrowthVisits', '10.0.14');

-- للتحقق: القيم الأربع يجب ألا تكون NULL أو صفرًا
SELECT COL_LENGTH('TrafficSourceDailyStats', 'Visits') AS has_source_visits,
       COL_LENGTH('PageViewDailyStats', 'Entries') AS has_page_entries,
       OBJECT_ID('VisitorDailyStats', 'U') AS visitor_table_id,
       (SELECT COUNT(*) FROM __EFMigrationsHistory WHERE MigrationId = '20261212151558_GrowthVisits') AS migration_recorded;
