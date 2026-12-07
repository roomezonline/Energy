# اسکیمای پایگاه داده — قاعدهٔ تک‌اسکیمایی

## تصمیم

تمام جدول‌ها در اسکیمای **`dbo`** هستند و جدول‌های جدید هم باید در همین اسکیما ساخته شوند.

## چرا قبلاً دو اسکیما داشتیم؟

ورود SQL (`hamandis_hamandis`) اسکیمای پیش‌فرضش `hamandis_hamandis` بود، نه `dbo`.
بنابراین هر جدولی که با نام بدون پیشوند ساخته می‌شد (مثلاً `CREATE TABLE Foo`) در آن
اسکیما می‌افتاد، در حالی که بقیهٔ جدول‌ها در `dbo` بودند. نتیجه ۳۹ جدول در `dbo` و
۶ جدول در `hamandis_hamandis` بود. کار می‌کرد فقط به این دلیل که SQL Server نام بدون
پیشوند را اول در اسکیمای پیش‌فرض و بعد در `dbo` جست‌وجو می‌کند — یعنی یک وابستگی پنهان
و شکننده.

## کاری که انجام شد

1. شش جدول باقی‌مانده با `ALTER SCHEMA dbo TRANSFER ...` به `dbo` منتقل شدند
   (کلیدهای خارجی و داده‌ها حفظ شدند).
2. اسکیمای پیش‌فرض کاربر دیتابیس `dbo` شد:
   `ALTER USER hamandis_hamandis WITH DEFAULT_SCHEMA = dbo;`
3. اسکیمای خالی قدیمی حذف شد.
4. در کد، مدل EF صریحاً به `dbo` پین شد:

   ```csharp
   // EnergyMonitor/Data/AppDbContext.cs
   // EnergyMonitor.Infrastructure/Data/AppDbContext.cs
   model.HasDefaultSchema("dbo");
   ```

   و جدول جدید تعرفهٔ خانگی هم صریح است:

   ```csharp
   builder.ToTable("ResidentialTariffBands", "dbo");
   ```

`HasDefaultSchema("dbo")` باعث می‌شود EF حتی اگر روزی login دیگری با اسکیمای
پیش‌فرض متفاوت استفاده شود، همه‌چیز را با `[dbo].` بسازد و بخواند. `EnsureCreated()`
روی دیتابیس تازه هم همهٔ جدول‌ها را در `dbo` می‌سازد.

## قاعده برای تغییرات آینده

- هر جدول جدید (چه EF چه SQL خام) باید در `dbo` باشد.
- در SQL خام، نام جدول را با پیشوند بنویسید: `dbo.MyTable`.
- اگر روی سرور دیگری مستقر شد، مطمئن شوید اسکیمای پیش‌فرض کاربر دیتابیس `dbo` است.
- برای بررسی وضعیت:

  ```sql
  SELECT s.name, COUNT(*) FROM sys.tables t
  JOIN sys.schemas s ON s.schema_id = t.schema_id
  GROUP BY s.name;
  ```

  باید فقط یک سطر `dbo` برگردد.
