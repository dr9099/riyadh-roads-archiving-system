# أرشيف شركة طرق الرياض للمقاولات

تطبيق Windows بـC# وWPF وSQLite، وخادم ASP.NET Core وPostgreSQL، وموقع تحميل ولوحة مالك منفصلة. جميعها تستهدف .NET 10. عنوان السيرفر ومفتاح التحقق إعدادان خلفيان، ولا توجد شاشة تطلب من الموظف كتابة عنوان اتصال.

**حالة التسليم: تنفيذ متصل قابل للبناء والاختبار، لم يعتمد بعد كإصدار إنتاج نهائي.** لا تستخدم حزمة المعاينة القديمة في `.artifacts/preview-win-x64` للعمل الحقيقي. توجد وظائف تحتاج استكمالاً واختبار قبول، إلى جانب النطاق وحسابات الخدمات الخارجية والقبول الميداني. حقول النماذج أُنشئت بتفويض صاحب المشروع وأصبحت قابلة للتعديل من إعدادات الأدمن.

تسجيل الموظفين بدعوات الأدمن: رمز مرتبط بالهاتف والبريد، صالح 72 ساعة ولمرة واحدة، دون خدمة رسائل. الدعوة اعتماد من الشركة ولا تثبت ملكية الهاتف. الاستعادة بكلمة مرور مؤقتة يصدرها الأدمن ويلزم تغييرها قبل فتح الأعمال.

## الوثائق

- [تجهيز ونشر الخادم على Vercel](docs/VERCEL.ar.md).
- [ملخص النظام وحدود التنفيذ](docs/SYSTEM.ar.md).
- [دليل المستخدم والمخططات المرئية — افتحه في المتصفح](docs/guide.ar.html).
- [دليل إعداد السيرفر والنشر والتعافي](docs/DEPLOYMENT.ar.md).
- [اختبارات القبول والمتبقي للإطلاق](docs/ACCEPTANCE.ar.md).
- [القرارات المعتمدة](docs/DECISIONS.ar.md).
- [مصدر مخططات التدفق](docs/flows.mmd).

## البناء والتحقق

```powershell
$env:MSBuildEnableWorkloadResolver='false'
& .\.tools\dotnet\dotnet.exe build src/Riyadh.Archive.Desktop
& .\.tools\dotnet\dotnet.exe build src/Riyadh.Archive.Server
& .\.tools\dotnet\dotnet.exe run --project tests/Riyadh.Archive.Tests
& .\.tools\dotnet\dotnet.exe run --project tests/Riyadh.Archive.Desktop.Tests
```

يتضمن جهاز التطوير SDK 10.0.404 في `.tools/dotnet` بعد التحقق من بصمة Microsoft. ليس جزءاً من الشيفرة أو حزمة التوزيع. يمكن استخدام SDK مطابق مثبت على جهاز البناء. مصادر NuGet مقيدة بمرآة Microsoft العامة، ومصدر NuGet الرسمي لمكتبة NTwain فقط. تدقيق الثغرات يستخدم بيانات NuGet الرسمية بصورة مستقلة.

اختبارات HTTP تنشئ قاعدة مؤقتة مستقلة وتحذف قاعدة الاختبار التي أنشأتها فقط. تحتاج PostgreSQL محلياً وحساباً مسموحاً له بإنشاء قواعد اختبار. لا تمرّر لها حساب الإنتاج:

```powershell
$env:RR_TEST_POSTGRES='Host=127.0.0.1;Port=15432;Username=rrtest;Database=postgres'
& .\.tools\dotnet\dotnet.exe run --project tests/Riyadh.Archive.Server.Tests
```

لقياس جلب التغييرات على 50 حساباً مصطنعاً داخل قاعدة الاختبار نفسها:

```powershell
& .\.tools\dotnet\dotnet.exe run --project tests/Riyadh.Archive.Server.Tests -- --load
```

ينشئ 5000 مستند مصطنع، ويتحقق من الخصوصية وصفحات المزامنة، ويحفظ المقاييس في `.artifacts/incremental-load-check.json`. القياس محلي ومحدد النطاق؛ راجع حدود نتائجه في وثيقة القبول.

## إعداد النشر والحزمة

بعد تحديد النطاق، شغّل `scripts/New-Deployment.ps1` بمعاملات النطاق وهاتف الأدمن وبريده. يولد أسراراً فريدة وملف `client-config.json` عاماً. لا يطبع الأسرار ولا يستبدل مفاتيح نشر موجودة.

`Publish-Release.ps1 -ClientConfig <path>` يبني ملف `RiyadhArchive.exe` واحداً لـWindows x64، مضمّناً .NET ومكتباته وإعداد الاتصال العام وإشعارات التراخيص. لا يحتاج الموظف ملف إعدادات أو DLL بجواره أو تثبيت .NET. ملف `client-config.json` مدخل بناء فقط، ولا يوزّع مع التطبيق. ينشئ السكربت ZIP يحتوي EXE فقط وبصمة SHA-256، ويتطلب شهادة الشركة عبر `-CertificateThumbprint` واجتياز التدقيق الشبكي للمكتبات. لا توجد أسرار السيرفر داخل الحزمة.

`deploy/compose.yaml` يجهز PostgreSQL وAPI وبوابة HTTPS مع تخزين دائم. يضيف `deploy/rolling-deploy.sh` تحديث API بين نسختين مع فحص الجاهزية والرجوع على مضيف واحد. راجع دليل النشر وتمرين القبول على Linux قبل استخدامهما لأعمال الشركة.

## الشيفرة

- `src/Riyadh.Archive.Core`: المستندات والحسابات والعقود المشتركة وتصريح الأوفلاين.
- `src/Riyadh.Archive.Storage`: التخزين المشفر والتاريخ والمزامنة والنسخ والاستعادة.
- `src/Riyadh.Archive.Desktop`: مساحة الموظف والأدمن والدردشة والتقارير والمسح وGoogle Drive.
- `src/Riyadh.Archive.Server`: المصادقة وOTP والتصاريح والمزامنة والصلاحيات ولوحة المالك والموقع.
- `tests`: اختبارات ببيانات مصطنعة؛ لا تعتمد على مستندات الشركة.

لا يُنشر مجلد `.tools` أو `.artifacts` أو ملف `.env` إلى الموقع العام. لا تعِد توليد مفاتيح الخادم لتحديث إصدار التطبيق؛ فقدها يمنع فك بيانات محفوظة.

## مرشح rc.4

القوالب الثلاثة عشر متاحة من إعدادات الشركة. حزمة الموظف الحالية في `.artifacts/candidate-rc4-win-x64` وتضيف TWAIN المنفصل ومسودات المسح المشفرة. ملف إشعارات ترخيص NTwain مضمن في التطبيق وحزمة التوزيع.

حزمة السيرفر rc.5 في `.artifacts/server-rc5-verified`. تضيف سقف تسجيل دخول مشتركاً بين نسختي API وتعزل ملفات لوحة المالك عن الموقع العام. تظل متوافقة مع تطبيق rc.4. راجع نتائج القبول قبل ربط الحزم بنطاق الشركة.

اختبار الملفات المشفرة دون قاعدة بيانات:

```powershell
& .\.tools\dotnet\dotnet.exe run --project tests/Riyadh.Archive.Server.Tests -- --offline-recovery
```

نتيجة اختبارات PostgreSQL السابقة لا تعتمد تلقائياً للتعديلات الجديدة. راجع وثيقة القبول وملف `.artifacts/release-info-rc3.json` لمعرفة ما اختُبر فعلاً.
