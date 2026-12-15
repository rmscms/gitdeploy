# Telegram Multi-Group & Ops Routing — Handoff Spec

> **مبدأ:** جمع‌بندی گفتگو از پروژه `c:\laragon\www\trade` برای گسترش بستر تلگرام + AI در `GitDeployPro`.
> **تاریخ:** 2026-12-15

---

## ۱. هدف اصلی (چرا این تغییر لازم است؟)

`GitDeployPro` در حال حاضر به تلگرام و موتورهای AI (`Cursor` / `Claude` CLI) متصل است و عکس/فایل هم دریافت و پردازش می‌کند، اما معماری فعلی **تک‌چت و تک‌پروژه** است (`TelegramActiveProjectPath` واحد + `LastChatId` واحد + پرامپت کدنویسی ثابت).

کاربر می‌خواهد از همین بستر `GitDeployPro` برای **گروه‌های عملیاتی (Ops Groups)** در کنار چت کدنویسی شخصی خودش استفاده کند، از جمله:

1. **گروه فیش واریزی پروژه `trade` (`c:\laragon\www\trade`):**
   - کاربر و همکاران عکس رسید بانکی را در گروه می‌گذارند.
   - AI عکس را می‌خواند (مبلغ به تومان، کد پیگیری، تشخیص رسید واقعی در برابر عکس غیرمرتبط، در صورت نیاز شماره کارت/شبا یا کپشن مشتری).
   - فیش از طریق API سمت `trade` ثبت می‌شود و بات روی همان عکس ریپلای می‌زند: `✅ ثبت شد با مبلغ ... تومان`.
2. **گروه عملیات پروژه `boursePro` (`c:\laragon\www\bourse`):**
   - `boursePro` API داخلی دارد.
   - کاربر/همکاران در گروه اختصاصی `boursePro` درخواست ثبت عملیات می‌دهند و AI باید دقیقاً بداند این پیام مربوط به `boursePro` است (نه پروژه فعال فعلیِ چت کدنویسی!) و بدون قاطی کردن با پروژه‌های دیگر آن را ثبت کند.
3. **توسعه‌پذیری برای گروه‌ها/پروژه‌های بعدی:**
   - هر گروه جدید (یا حتی Topic در سوپرگروه) با تعریف یک Rule در تنظیمات `GitDeployPro` قابل اتصال باشد، بدون کدنویسی تکراری.

---

## ۲. مشکلات و محدودیت‌های کد فعلی `GitDeployPro` (بررسی‌شده)

1. **`LastChatId` سراسری و تداخل پاسخ‌ها:**
   - `Services/Telegram/TelegramRouter.cs` (حدود خط 75): روی هر پیام `_store.SetLastChatId(update.ChatId)` را بازنویسی می‌کند.
   - `Services/Telegram/CursorAgentBridge.cs` (خطوط ~1972, 2032, 2290, 2319) و `Services/Telegram/ClaudeAgentBridge.cs` (خطوط ~464, 508, 589): پاسخ‌ها و وضعیت‌ها را به `_store.GetLastChatId()` ارسال می‌کنند.
   - **خطر:** اگر در گروه همکاران پیامی بیاید و همزمان در چت خصوصی کدنویسی انجام شود، پاسخ کدنویسی ممکن است به گروه همکاران ارسال شود (یا برعکس) و کیبورد دیپلوی (`TelegramDeployCoordinator.BuildReplyKeyboard`) در گروه نمایش داده شود.
2. **فیلتر کاربر مجاز یکپارچه (`TelegramAllowedUserIds`):**
   - `Services/Telegram/TelegramRouter.cs` (خطوط ~70-73): فقط `update.UserId` را با لیست کل برنامه چک می‌کند.
   - نباید آیدی همکاران گروه رسید به `TelegramAllowedUserIds` اصلی اضافه شود (چون دسترسی `/deploy`, `/term`, SSH و کدنویسی می‌گیرند).
3. **پرامپت و سشن کدنویسی مشترک:**
   - `Services/Telegram/CursorAgentBridge.cs` (خطوط ~1032-1100): پرامپت هاردکد شده برای coding agent است و روی کلید `TelegramPaths.ToProjectKey(projectPath)` صف‌بندی و resume می‌شود.
   - گروه‌های عملیاتی باید **سشن و صف مستقل** و **پرامپت اختصاصی** (غیرکدنویسی / بدون تغییر فایل کد) داشته باشند.
4. **ناقص بودن متادیتای پیام گروهی در `TelegramBotClient`:**
   - `Services/Telegram/TelegramBotClient.cs` (`ParseIncoming` حدود خط 323 و `SendMessageAsync` حدود خط 65):
     - فعلاً `chat.type` (`private`/`group`/`supergroup`), `message_thread_id`, `media_group_id` در `TelegramIncomingUpdate` (`Models/TelegramChatMessage.cs`) پارس نمی‌شوند.
     - ارسال پاسخ با `reply_to_message_id` و `message_thread_id` پیاده نشده (در گروه، ریپلای روی همان پیام/عکس ضروری است).
5. **محدودیت Privacy Mode تلگرام در گروه‌ها:**
   - برای دیدن پیام‌ها و عکس‌های عادی در گروه، بات باید یا در گروه **Admin** شود یا در BotFather گزینه `Group Privacy` خاموش شود.

---

## ۳. معماری پیشنهادی برای پیاده‌سازی در `GitDeployPro`

### الف) مدل `TelegramGroupRule` (در `GlobalConfig` یا فایل جدا مثل `telegram-groups.json`)
برای هر گروه/تاپیک:
- `Id` (string)
- `Enabled` (bool)
- `Title` (string — نام نمایشی، مثلاً «فیش‌های صرافی» یا «ثبت‌های BoursePro»)
- `ChatId` (long — آیدی منفی گروه)
- `MessageThreadId` (long? — اختیاری برای پشتیبانی از Forum Topics در سوپرگروه)
- `ProjectPath` (string — پروژه هدف ثابت برای این گروه، مستقل از پروژه فعال چت خصوصی)
- `AllowedUserIds` (string / `List<long>` — کاربران مجاز همین گروه؛ خالی = همه اعضای گروه یا فقط لیست مشخص)
- `RoleMode`:
  - `OpsAgent` (عملیاتی: بدون دسترسی به دستورات `/deploy`, `/term`, `/project`, `/wipe`, کیبورد دیپلوی و ویرایش کد)
  - `CodingProject` (اختیاری برای آینده: گروه کدنویسی متصل به یک پروژه ثابت)
- `TriggerMode`:
  - `PhotoOrDocumentOnly` (مناسب گروه فیش `trade`؛ روی چت عادی همکاران سکوت کند)
  - `AllMessages` (مناسب گروه `boursePro`)
  - `MentionOrReplyOnly`
- `StatelessPerMessage` (bool — برای گروه رسید `true` تا هر عکس مستقل و One-Shot تحلیل شود و مبلغ قبلی قاطی نشود)
- `SystemPrompt` و/یا `InstructionsFilePath` (مسیر فایل `.md` دستورالعمل اختصاصی گروه)
- *(اختیاری و بسیار توصیه‌شده برای کارهای مالی)* `PostJsonWebhook` / `ReceiptApiAction`:
  - AI فقط JSON ساخت‌یافته برگرداند (`is_receipt`, `amount_irt`, `tracking_code`, `confidence`, `dest_account_hint`, ...).
  - خود C# در `GitDeployPro` خروجی را validate کند و API سایت مقصد (`trade`) را با فایل عکس صدا بزند؛ فقط پس از موفقیت `2xx` پاسخ «✅ ثبت شد» بدهد (حذف ریسک توهم AI در ثبت مالی).

### ب) تفکیک در `TelegramRouter.HandleIncomingAsync`
1. قبل از `IsAllowed(update.UserId, config.TelegramAllowedUserIds)` و قبل از `_store.SetLastChatId(update.ChatId)`:
   - فرمان کمکی `/chatid` (فقط برای ادمین‌های موجود در `TelegramAllowedUserIds`) در هر گروهی پاسخ دهد و `ChatId` و `MessageThreadId` را نمایش دهد تا تنظیم گروه آسان باشد.
   - اگر `(update.ChatId, update.MessageThreadId)` با یک `TelegramGroupRule` فعال تطابق داشت:
     - به هیچ وجه `SetLastChatId` صدا زده نشود.
     - فقط مجوز `rule.AllowedUserIds` چک شود.
     - دستورات مدیریتی (`/deploy`, `/term`, `/project`, `/model`, `/restart`, `/wipe`) مسدود باشند.
     - پیام بر اساس `rule.TriggerMode` فیلتر و به مسیر مستقل گروه ارسال شود.
2. اگر با هیچ گروهی تطابق نداشت → دقیقاً رفتار فعلی چت خصوصی اجرا شود (بدون تغییر برای workflow فعلی).

### ج) ایزوله‌سازی صف، سشن و آدرس بازگشت پاسخ (Reply Context)
- عبور دادن `TelegramReplyTarget` (`ChatId`, `ReplyToMessageId`, `MessageThreadId`, `SuppressDeployKeyboard`) در طول `AgentFacade` → `CursorAgentBridge` / `ClaudeAgentBridge` (و `TelegramOutboundQueue`) به جای خواندن `GetLastChatId()`.
- استفاده از کلید صف/سشن مستقل برای هر Rule (مثلاً `rule:{ruleId}`) و در حالت `StatelessPerMessage = true` اجرای One-Shot بدون `--resume` در پوشه موقت/ایزوله.
- پشتیبانی از `reply_to_message_id` و `message_thread_id` در `TelegramBotClient.SendMessageAsync` و `TelegramOutboundQueue`.

### د) بخش UI در `GitDeployPro`
- در تنظیمات تلگرام `GitDeployPro` یک بخش/تب مدیریت **گروه‌ها (Group Rules)** اضافه شود:
  - افزودن / ویرایش / فعال-غیرفعال / حذف Rule
  - فیلدهای `Title`, `ChatId`, `TopicId`, `ProjectPath`, `AllowedUserIds`, `TriggerMode`, `StatelessPerMessage`, `SystemPrompt` / `InstructionsFile`
  - راهنمای کوتاه نحوه گرفتن `ChatId` با دستور `/chatid` و ادمین کردن بات در گروه.

---

## ۴. وضعیت سمت `trade` (برای هماهنگی بعدی)

در ریپوی `c:\laragon\www\trade` فعلاً تغییرات commit-نشده زیر وجود دارد (مربوط به روش مستقیم روی سرور با OpenAI API):
- `api/app/Http/Controllers/Api/Telegram/WebhookController.php`
- `api/app/Services/Telegram/ReceiptAiVisionService.php`
- `api/app/Jobs/ProcessTelegramInboxAiJob.php`
- `api/app/Models/TelegramReceiptGroup.php`
- `api/database/migrations/2026_12_15_130000_receipt_ai_inbox_and_groups.php`
- `api/app/Http/Controllers/Develop/DevelopProbeController.php` (`GET/POST /api/develop/receipt-ai/groups`)
- **نکته باگ در `trade`:** در `api/public/tgapp/app.js` خطوط 708-716 متغیر `f` قبل از `var f = S.form = ...` استفاده شده است.

برای اتصال `GitDeployPro` به `trade` در مرحله بعد، سمت `trade` تنها یک API تمیز ثبت فیش (مثلاً `POST /api/bot/receipts` با توکن امن + چک تکراری بودن فایل/پیگیری + صدا زدن `DepositReceiptService::createMany`) لازم است.

---

## ۵. تصمیم‌هایی که در چت جدید `GitDeployPro` باید قبل از کدنویسی نهایی شوند

1. **یک بات یا دو بات؟**
   - استفاده از همین `gitDeployPro_bot` با تفکیک `ChatId` (سریع‌تر)، یا افزودن قابلیت توکن بات دوم اختصاصی برای گروه‌های عملیاتی؟
2. **مدل اجرای AI در گروه‌های Ops:**
   - حالت ۱: AI خودش از طریق CLI/curl/اسکریپت API داخلی را صدا بزند (مناسب `boursePro`).
   - حالت ۲: AI فقط JSON خروجی بدهد و خود `GitDeployPro` (C#) فایل + JSON را به API بفرستد (ایمن‌تر برای فیش `trade`).
   - یا پشتیبانی از هر دو حالت در تنظیمات هر Rule؟
3. **پشتیبانی از هر دو موتور (`Cursor` و `Claude`) یا اولویت با یکی؟**
4. **برای گروه فیش `trade`:** آیا مشتری و حساب بانکی در کل گروه ثابت است یا از روی کپشن و شماره کارت/شبا داخل عکس تعیین می‌شود؟
