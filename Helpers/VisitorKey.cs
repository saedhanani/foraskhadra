using System.Security.Cryptography;
using System.Text;

namespace Foras_Khadra.Helpers
{
    /// <summary>
    /// بصمة الزائر لعدّ الزيارات والزوار الفريدين بلا كوكيز (خطة النمو 0.1): HMAC لعنوان IP مع اسم المتصفح بمفتاح سري.
    /// البصمة تعيش في الذاكرة فقط (نافذة الزيارة 30 دقيقة) ولا تُكتب في أي جدول ولا سجل؛ ما يُحفظ هو خانات HyperLogLog.
    /// المفتاح ثابت بين الأيام (App_Data/visitor-key.bin) حتى يُعدّ زائر الأمس واليوم زائرًا واحدًا في الشهر.
    /// تقدير لا إحصاء: من يتشاركون شبكة واحدة وجهازًا من الطراز نفسه يُعدّون واحدًا، ومن ينتقل من wifi إلى بيانات الهاتف يُعدّ اثنين.
    /// </summary>
    public sealed class VisitorKey
    {
        private readonly byte[] _secret;

        public VisitorKey(byte[] secret) => _secret = secret;

        /// <summary>يقرأ المفتاح من الملف أو يولّده؛ إن تعذّرت الكتابة فمفتاح مؤقت حتى إعادة التشغيل.</summary>
        public static VisitorKey Load(string path, ILogger? log = null)
        {
            try
            {
                if (File.Exists(path))
                {
                    var existing = File.ReadAllBytes(path);
                    if (existing.Length == 32) return new VisitorKey(existing);
                }
                var secret = RandomNumberGenerator.GetBytes(32);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, secret);
                return new VisitorKey(secret);
            }
            catch (Exception ex)
            {
                log?.LogWarning(ex, "visitor-key.bin not readable/writable; unique visitors use a temporary key until restart");
                return new VisitorKey(RandomNumberGenerator.GetBytes(32));
            }
        }

        public ulong? For(string? ip, string? userAgent)
        {
            if (string.IsNullOrEmpty(ip)) return null;
            var hash = HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(ip + "|" + userAgent));
            return BitConverter.ToUInt64(hash, 0);
        }
    }
}
