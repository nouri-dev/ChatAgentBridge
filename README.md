# ChatAgentBridge

ابزار محلی برای کار کردن با چت‌بات‌های وب (ChatGPT / Claude / Gemini) مثل یک Agent،
بدون API Key و بدون هزینهٔ اضافه: فقط همان اشتراک ارزان چت‌بات.

چت‌بات به فایل‌های پروژه دسترسی ندارد؛ این ابزار واسط می‌شود:

```text
پروژهٔ تو ──pack──► context-pack.md ──پیست در چت‌بات──► پاسخ (Patch)
پاسخ چت‌بات ──apply──► پیش‌نمایش Diff ──تأیید تو──► اعمال + پشتیبان + Build/Test
```

- هیچ اتصال شبکه‌ای ندارد؛ چیزی خودکار ارسال نمی‌شود.
- فایل‌های حساس (`.env`، `appsettings*.json`، کلیدها و هر فایلی که داخلش
  رمز/کلید دیده شود) هرگز وارد بسته نمی‌شوند و Patch روی آن‌ها رد می‌شود.
- قبل از اعمال، کل Patch اعتبارسنجی می‌شود؛ اگر یک بخش خراب باشد هیچ فایلی تغییر نمی‌کند.
- از فایل‌های قبلی پشتیبان گرفته می‌شود و با `restore` برمی‌گردند.

## نیازمندی

.NET 10 SDK (همانی که با Visual Studio داری). هسته و خط فرمان هیچ پکیجی
ندارند؛ فقط نسخهٔ دسکتاپ پکیج رسمی WebView2 مایکروسافت را دارد که هنگام
اولین Build خودش خودکار از NuGet دانلود می‌شود.

## اجرا

### محیط کاربری گرافیکی (پیشنهادی)

```powershell
cd ChatAgentBridge
dotnet run --project src/ChatAgentBridge -- ui "D:\my website\AmirPortfolio"
```

مرورگر روی `http://127.0.0.1:5317` با یک توکن تصادفی مخصوص همان اجرا باز
می‌شود؛ فقط روی کامپیوتر خودت است، از بیرون قابل دسترسی نیست و لینک توکن‌دار
را نباید به کسی بدهی. پنج تب دارد: «پروژه و اسکن» (با پروژه‌های اخیر،
بدون تایپ دوبارهٔ مسیر)، «ساخت بسته» (با حالت‌های توسعه قابلیت، رفع باگ،
بررسی کد، بازسازی و آموزش، و تقسیم بستهٔ بزرگ به پیام‌های شماره‌دار)،
«بررسی تغییرات» (پیست پاسخ، هشدار پاسخ ناقص با پیام ادامهٔ آماده، Diff،
تأیید و اعمال با Build/Test)، «حافظه و ادامه» و «تغییرات Git» (فقط خواندنی).

### برنامهٔ دسکتاپ ویندوز (پیشنهادی، v0.7)

همان رابط فارسی، ولی داخل یک پنجرهٔ واقعی ویندوز (WinForms + WebView2)؛
بدون تب مرورگر و بدون پنجرهٔ سیاه. انتخاب پوشه با پنجرهٔ استاندارد
ویندوز، تشخیص خودکار پاسخ چت‌بات در کلیپ‌بورد (با تأیید تو وارد بخش
بررسی تغییرات می‌شود، هرگز خودکار اعمال نمی‌شود)، کشیدن فایل پاسخ
(`.md`/`.txt`) داخل پنجره، نشستن کنار ساعت ویندوز و یادآوری آخرین
پروژه و اندازهٔ پنجره.

یک بار در PowerShell داخل پوشهٔ پروژه بزن:

```powershell
.\publish-win.ps1
```

اولین Build پکیج WebView2 را خودکار دانلود می‌کند (فقط بار اول اینترنت
لازم است). برنامه در `dist-desktop\ChatAgentBridge.Desktop.exe` ساخته و
میانبرش روی دسکتاپ گذاشته می‌شود؛ از آن به بعد دوبار کلیک کافی است.
برای اجرا .NET 10 Runtime و WebView2 Runtime لازم است؛ دومی روی بیشتر
ویندوزها همراه Edge از قبل نصب است و اگر نبود، خود برنامه لینک نصب
رسمی مایکروسافت را نشان می‌دهد.

بدون Build هم می‌توانی مستقیم اجراش کنی:

```powershell
dotnet run --project src/ChatAgentBridge.Desktop -- "D:\my website\AmirPortfolio"
```

نسخهٔ قدیمی خط فرمان و exe تکی هنوز هست: `.\publish-win.ps1 -Cli`
فایل `dist\chatbridge.exe` را می‌سازد و `ChatAgentBridge.bat` اول نسخهٔ
دسکتاپ، بعد exe خط فرمان و در نبود هر دو `dotnet run` را اجرا می‌کند.

### خط فرمان

```powershell
cd ChatAgentBridge
dotnet run --project src/ChatAgentBridge -- init "D:\my website\AmirPortfolio"
```

بعد فایل `.chatbridge/PROJECT_CONTEXT.md` داخل پروژه‌ات را یک بار پر کن
(معماری، قراردادها، دستور Build/Test؛ کوتاه نگهش دار).

حافظهٔ پروژه هم داخل همان پوشه است: `DECISIONS.md` برای تصمیم‌هایی که
چت‌بات نباید بدون اجازه عوض کند (از تب «حافظه و ادامه» هم می‌توانی اضافه
کنی) و `TASK_HISTORY.md` که بعد از هر اعمال، موفق یا ناموفق، خودکار ثبت
می‌شود. هر دو در بستهٔ Context به چت‌بات گفته می‌شوند تا کار قبلی را
دوباره نسازد یا خراب نکند.

### ۱) ساخت بستهٔ Context برای یک کار

```powershell
dotnet run --project src/ChatAgentBridge -- pack "D:\my website\AmirPortfolio" `
  --task "Add comment moderation: Approved flag on Comment and admin approve action" `
  --files "Models/Comment.cs,Controllers/CommentsController.cs" `
  --budget 30000
```

خروجی `context-pack.md` شامل این‌هاست:

1. شرح کار + دستور قالب پاسخ برای چت‌بات
2. خلاصهٔ ثابت پروژه (`PROJECT_CONTEXT.md`)
3. نقشهٔ فشردهٔ کل پروژه (فقط امضای کلاس‌ها و متدها، بدون بدنه)
4. راهنمای وابستگی: تایپ‌هایی که فایل‌های انتخاب‌شده استفاده می‌کنند کجا تعریف شده‌اند
5. متن کامل فقط فایل‌های مرتبط با همان کار

اگر `--files` ندهی، از کلمات داخل `--task` فایل‌های مرتبط را حدس می‌زند؛ فارسی هم می‌شود، مثلاً «تأیید نظرات کاربران» فایل‌های `Comment` را پیدا می‌کند.
اگر بسته از بودجهٔ توکن بیشتر شود، کم‌اهمیت‌ترین فایل‌ها به «فقط امضا» تبدیل می‌شوند
و هشدار می‌گیری؛ کل پروژه هرگز یکجا ارسال نمی‌شود.

### ۲) پاسخ چت‌بات را ذخیره و اعمال کن

محتوای `context-pack.md` را در چت‌بات پیست کن. پاسخش را در `reply.md` ذخیره کن، بعد:

```powershell
dotnet run --project src/ChatAgentBridge -- apply "D:\my website\AmirPortfolio" --response reply.md
```

اول Diff را می‌بینی، تأیید می‌کنی، بعد اعمال می‌شود، پشتیبان گرفته می‌شود و
Build/Test تعریف‌شده در `.chatbridge/config.json` اجرا می‌شود.
اگر Build خراب شد، متن خطا را به همان چت‌بات بده تا Patch اصلاحی بدهد،
یا با دستور زیر برگرد:

```powershell
dotnet run --project src/ChatAgentBridge -- restore "D:\my website\AmirPortfolio"
```

### دستورهای دیگر

```powershell
# کدام فایل‌ها سنگین‌اند و کل پروژه چند توکن است؟
dotnet run --project src/ChatAgentBridge -- scan "D:\my website\AmirPortfolio"

# فقط پیش‌نمایش، بدون تغییر
dotnet run --project src/ChatAgentBridge -- apply . --response reply.md --dry-run

# بستهٔ ادامهٔ کار برای یک چت‌بات تازه (بدون تاریخچهٔ چت قبلی)
dotnet run --project src/ChatAgentBridge -- continue "D:\my website\AmirPortfolio"

# حالت رفع باگ با متن خطا، و تقسیم بسته به پیام‌های شماره‌دار
dotnet run --project src/ChatAgentBridge -- pack . --task "Fix login" --mode bugfix --error "NullReferenceException ..." --split 12000

# فایل‌های تغییرکرده نسبت به آخرین Commit (فقط خواندنی)
dotnet run --project src/ChatAgentBridge -- git-status "D:\my website\AmirPortfolio"

# تست خود ابزار
dotnet run --project src/ChatAgentBridge -- selftest
```

## قالب Patch که چت‌بات باید برگرداند

داخل هر بستهٔ Context برای چت‌بات توضیح داده می‌شود. خلاصه‌اش در
[docs/PROTOCOL.md](docs/PROTOCOL.md) و نمونه در [examples/reply.md](examples/reply.md).

## نقشهٔ راه

- [x] v0.1 اسکن + نقشهٔ امضاها + بستهٔ بودجه‌دار + اعمال Patch با تأیید و پشتیبان
- [x] v0.2 محیط کاربری محلی فارسی (`chatbridge ui`)
- [x] v0.3 اصلاحات ایمنی اولویت اول: توکن یک‌بارمصرف هر اجرا و بررسی
  Origin/Host در رابط گرافیکی، Diff دقیق خط‌به‌خط، قفل هش پیش‌نمایش
  (تغییر پاسخ بعد از Preview اعمال نمی‌شود)، Rollback خودکار هنگام شکست
  نوشتن، رد مسیرهای Symlink/Junction و حفظ پایان‌خط CRLF فایل‌ها
- [x] v0.4 انتخاب خودکار فارسی (نظرات ← Comment و مانند آن)، راهنمای
  وابستگی Razor/DI/EF، گزارش فایل‌های ردشده و حذف‌شده از بسته، اسکن سریع
  با هرس پوشه‌های bin/obj/node_modules، قفل تغییر فایل بین Preview و
  Apply و بستهٔ آمادهٔ خطای Build/Test برای چت‌بات (دکمهٔ «کپی بستهٔ خطا»
  در رابط گرافیکی و `.chatbridge/error-pack.md` در خط فرمان)
- [x] v0.5 پروژه‌های اخیر (بدون تایپ دوبارهٔ مسیر)، حافظهٔ پروژه
  (`DECISIONS.md` + تاریخچهٔ خودکار `TASK_HISTORY.md` داخل هر بسته)،
  بستهٔ ادامهٔ کار برای چت‌بات تازه (`continue` و دکمهٔ «بستهٔ ادامهٔ
  کار»)، قوانین ضدتکرار در دستورهای بسته و رابط گرافیکی تب‌دار
- [x] v0.6 حالت‌های بسته (توسعه قابلیت/رفع باگ/بررسی کد/بازسازی/آموزش)،
  تقسیم بسته به پیام‌های شماره‌دار، تشخیص پاسخ ناقص با پیام ادامهٔ آماده،
  پروندهٔ خودکار هر وظیفه در `.chatbridge/tasks/`، ثبت خطاها و اشتباه‌های
  چت‌بات در `.chatbridge/ERRORS.md` (در بستهٔ بعدی به‌صورت هشدار می‌آید) و
  پنل فقط‌خواندنی تغییرات Git
- [x] v0.7 برنامهٔ دسکتاپ ویندوز (WinForms + WebView2): پنجرهٔ واقعی،
  انتخاب پوشهٔ نیتیو، تشخیص پاسخ در کلیپ‌بورد، کشیدن فایل پاسخ، سینی
  سیستم، تک‌نمونه‌ای و میانبر دسکتاپ با `publish-win.ps1`
- [ ] Preset برای هر بخش پروژه (مثلاً articles، comments، admin)

## مجوز

MIT
