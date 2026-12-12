using System.Numerics;

namespace Foras_Khadra.Helpers
{
    /// <summary>
    /// عدّ الزوار الفريدين بلا تخزين أي معرّف (خطة النمو 0.1): HyperLogLog بـ 4096 خانة (4 KB لليوم، خطأ معياري ≈ 1.6%).
    /// الخانة تحفظ أطول سلسلة أصفار رُئيت فقط، فلا يُستخرج منها زائر ولا عنوان.
    /// دمج يومين = أكبر قيمة في كل خانة، فزوار الشهر = دمج خانات أيامه (الزائر المتكرر لا يُعدّ مرتين).
    /// </summary>
    public static class HyperLogLog
    {
        public const int Precision = 12;
        public const int Size = 1 << Precision;

        public static byte[] Empty() => new byte[Size];

        public static bool IsValid(byte[]? registers) => registers is { Length: Size };

        /// <summary>يضيف بصمة 64 بت: أعلى 12 بت تختار الخانة، والباقي يحدد الرتبة.</summary>
        public static void Add(byte[] registers, ulong hash)
        {
            var index = (int)(hash >> (64 - Precision));
            var rest = hash << Precision;
            var rank = rest == 0 ? 64 - Precision + 1 : BitOperations.LeadingZeroCount(rest) + 1;
            if (rank > registers[index]) registers[index] = (byte)rank;
        }

        /// <summary>مصفوفة جديدة = الأكبر من كل خانة (EF يكتشف التغيير بتبديل المصفوفة لا بتعديلها).</summary>
        public static byte[] Merge(byte[]? a, byte[]? b)
        {
            var result = Empty();
            if (IsValid(a)) Array.Copy(a!, result, Size);
            if (IsValid(b))
                for (var i = 0; i < Size; i++)
                    if (b![i] > result[i]) result[i] = b[i];
            return result;
        }

        public static int Estimate(byte[]? registers)
        {
            if (!IsValid(registers)) return 0;
            const double m = Size;
            var alpha = 0.7213 / (1 + 1.079 / m);
            double sum = 0;
            var zeros = 0;
            foreach (var r in registers!)
            {
                sum += Math.Pow(2, -r);
                if (r == 0) zeros++;
            }
            var estimate = alpha * m * m / sum;
            // الأعداد الصغيرة: العدّ الخطي أدق (الورقة الأصلية، Flajolet 2007)
            if (estimate <= 2.5 * m && zeros > 0) estimate = m * Math.Log(m / zeros);
            return (int)Math.Round(estimate);
        }
    }
}
