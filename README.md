# ChatAgentBridge

<img src="assets/icon.png" width="96" alt="ChatAgentBridge icon">

**Use cheap web chatbots (ChatGPT / Claude / Gemini / DeepSeek) like a coding agent — no API key, no extra subscription.**

ChatAgentBridge is a local, human-in-the-loop bridge for multi-file projects: it builds a focused, token-budgeted context pack from your codebase (secret files are always excluded), you paste it into any web chatbot, paste the reply back, review an exact diff, and only then apply — with backups, build/test, a structured error loop, per-project memory, and a Persian desktop UI (WinForms + WebView2) plus CLI. The core has zero package dependencies (.NET 10).

> مستندات کامل فارسی در ادامهٔ همین فایل است.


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
dotnet run --project src/ChatAgentBridge -- ui "C:\Projects\MyApp"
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
dotnet run --project src/ChatAgentBridge.Desktop -- "C:\Projects\MyApp"
```

نسخهٔ قدیمی خط فرمان و exe تکی هنوز هست: `.\publish-win.ps1 -Cli`
فایل `dist\chatbridge.exe` را می‌سازد و `ChatAgentBridge.bat` اول نسخهٔ
دسکتاپ، بعد exe خط فرمان و در نبود هر دو `dotnet run` را اجرا می‌کند.

### خط فرمان

```powershell
cd ChatAgentBridge
dotnet run --project src/ChatAgentBridge -- init "C:\Projects\MyApp"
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
dotnet run --project src/ChatAgentBridge -- pack "C:\Projects\MyApp" `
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
dotnet run --project src/ChatAgentBridge -- apply "C:\Projects\MyApp" --response reply.md
```

اول Diff را می‌بینی، تأیید می‌کنی، بعد اعمال می‌شود، پشتیبان گرفته می‌شود و
Build/Test تعریف‌شده در `.chatbridge/config.json` اجرا می‌شود.
اگر Build خراب شد، متن خطا را به همان چت‌بات بده تا Patch اصلاحی بدهد،
یا با دستور زیر برگرد:

```powershell
dotnet run --project src/ChatAgentBridge -- restore "C:\Projects\MyApp"
```

### دستورهای دیگر

```powershell
# کدام فایل‌ها سنگین‌اند و کل پروژه چند توکن است؟
dotnet run --project src/ChatAgentBridge -- scan "C:\Projects\MyApp"

# فقط پیش‌نمایش، بدون تغییر
dotnet run --project src/ChatAgentBridge -- apply . --response reply.md --dry-run

# بستهٔ ادامهٔ کار برای یک چت‌بات تازه (بدون تاریخچهٔ چت قبلی)
dotnet run --project src/ChatAgentBridge -- continue "C:\Projects\MyApp"

# حالت رفع باگ با متن خطا، و تقسیم بسته به پیام‌های شماره‌دار
dotnet run --project src/ChatAgentBridge -- pack . --task "Fix login" --mode bugfix --error "NullReferenceException ..." --split 12000

# فایل‌های تغییرکرده نسبت به آخرین Commit (فقط خواندنی)
dotnet run --project src/ChatAgentBridge -- git-status "C:\Projects\MyApp"

# تست خود ابزار
dotnet run --project src/ChatAgentBridge -- selftest
```

### v0.8: پروفایل چت‌بات، حلقهٔ رفع خطا و Checkpoint

در تب «ساخت بسته» چت‌بات مقصد را انتخاب کن (ChatGPT / Gemini / Claude /
DeepSeek / عمومی)؛ بودجهٔ توکن و اندازهٔ هر پیام متناسب با حساب رایگان
تنظیم می‌شود و آخرین انتخاب برای هر پروژه یادش می‌ماند. دکمهٔ «شروع کار
با X» بسته را می‌سازد، کپی می‌کند و سایت همان چت‌بات را در مرورگر باز
می‌کند؛ تو فقط پیست می‌کنی. قالب پاسخ هم قابل انتخاب است: Patch، فایل
کامل (`FULLFILE`، وقتی Patchها مدام خراب می‌شوند) یا فقط توضیح. پاسخ
تنبل («بقیه کد بدون تغییر»، `...`) تشخیص داده می‌شود و پیام آمادهٔ
درخواست فایل کامل ساخته می‌شود.

وقتی Build/Test شکست بخورد، خطاها ساخت‌یافته تجزیه می‌شوند (MSBuild،
tsc، Python) و با تلاش قبلی مقایسه می‌شوند: تازه، رفع‌شده، هنوز باقی و
برگشته. بستهٔ خطا فقط همان خطاها و فایل‌هایشان را دارد. بعد از سه تلاش
ناموفق برای یک وظیفه، برنامه پیشنهاد می‌کند مدل را عوض کنی یا وظیفه را
کوچک‌تر کنی. هیچ حلقه‌ای خودکار اعمال نمی‌شود؛ هر اصلاح تأیید تو را
می‌خواهد.

اگر محدودیت یک چت‌بات تمام شد، دکمهٔ «Checkpoint و ادامه با چت‌بات
دیگر» در تب «حافظه و ادامه» (یا دستور `checkpoint`) وضعیت دقیق وظیفه،
انجام‌شده/نشده، مشکلات، قوانین و قدم بعدی را آمادهٔ کپی می‌کند. تب
«وظیفه‌ها» پروندهٔ همهٔ کارها را نشان می‌دهد و دکمهٔ «نقشهٔ کدبیس»
نقشهٔ پروژه را در `.chatbridge/codebase-map.md` می‌سازد.

```powershell
dotnet run --project src/ChatAgentBridge -- pack . --task "..." --profile claude --format fullfile
dotnet run --project src/ChatAgentBridge -- checkpoint "C:\Projects\MyApp"
dotnet run --project src/ChatAgentBridge -- map "C:\Projects\MyApp"
```

### v0.9: اصلاحات تحلیل خارجی

- Build/Test دیگر نمی‌تواند تا ابد گیر کند: سقف زمانی دارد
  (`timeoutSeconds` در `.chatbridge/config.json`، پیش‌فرض ۶۰۰ ثانیه) و
  دستور گیرکرده با همهٔ فرایندهایش کشته می‌شود.
- خط خالی عمدی در لبهٔ SEARCH/REPLACE دیگر حذف نمی‌شود و CREATE/FULLFILE
  خط خالی اضافه نمی‌سازد.
- تشخیص پاسخ تنبل دقیق‌تر شد: `...` داخل کامنت یا رشته دیگر پاسخ را
  متوقف نمی‌کند؛ و اگر هشدار غیرساختاری بود، با گزینهٔ «با وجود هشدار
  اعمال کن» در رابط (یا `--force-warnings` در خط فرمان) می‌توانی آگاهانه
  اعمال کنی. پاسخ ناقص ساختاری (بلوک بسته‌نشده) همچنان هرگز اعمال نمی‌شود.
- مقایسهٔ خطاها با جابه‌جایی شمارهٔ خط پرنویز نمی‌شود.
- فیلتر اسرار قوی‌تر شد: Bearer token، `client_secret`، `api_key`،
  رشتهٔ اتصال دارای کاربر و JWT هم گرفته می‌شوند؛ کد عادی اشتباه گرفته
  نمی‌شود.
- Rollback از فایل پشتیبان واقعی برمی‌گرداند و اگر جایی شکست خورد،
  صریح گزارش می‌دهد؛ Restore ناقص هم صریح اعلام می‌شود.
- نوشتن‌های `.chatbridge` قفل دارند تا کلیک‌های هم‌زمان تاریخچه را خراب
  نکنند و دکمهٔ Visual Studio دیگر کل درخت نصب را اسکن نمی‌کند.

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
- [x] v0.8 میزکار چت‌بات‌ها: پروفایل ChatGPT/Gemini/Claude/DeepSeek با
  بودجه و اندازهٔ پیام مناسب حساب رایگان و دکمهٔ «شروع کار با X» (بسته
  ساخته و کپی می‌شود و سایت چت‌بات باز می‌شود)، حلقهٔ رفع خطای ساخت‌یافته
  (تجزیهٔ خطاهای MSBuild/tsc/Python، مقایسهٔ تازه/رفع‌شده/باقی/برگشته با
  تلاش قبلی، شمارش تلاش‌ها و هشدار تعویض مدل)، Checkpoint برای ادامه با
  چت‌بات دیگر، قالب پاسخ فایل کامل (`FULLFILE`) و تشخیص پاسخ تنبل
  («بقیه بدون تغییر»/«...»)، تب وظیفه‌ها، نقشهٔ کدبیس
  (`.chatbridge/codebase-map.md`) و پیشنهاد اصلاح درخواست مبهم
- [x] v0.9 اصلاحات تحلیل خارجی: Timeout برای Build/Test، حفظ خط خالی
  لبهٔ SEARCH/REPLACE، تشخیص دقیق‌تر پاسخ تنبل با امکان اعمال آگاهانه با
  هشدار، کلید خطای پایدار در برابر جابه‌جایی خط، فیلتر اسرار قوی‌تر،
  Rollback از پشتیبان واقعی با گزارش شکست، قفل نوشتن‌های `.chatbridge`
- [ ] Preset برای هر بخش پروژه (مثلاً articles، comments، admin)
- [ ] تحلیل عمیق‌تر کد C# با Roslyn (نسخهٔ متمرکز جدا)

## مجوز

MIT
