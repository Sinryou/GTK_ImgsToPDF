namespace ImgsToPDF.Shared {
    /// <summary>
    /// 遵循 Windows 资源管理器自然排序规范的路径/字符串比较器
    /// （"img2.jpg" 排在 "img10.jpg" 之前，而不是按字符序把 "10" 排到 "2" 前面）。
    ///
    /// Windows 上复用系统实现 <see cref="NativeMethods.StrCmpLogicalW"/>；
    /// 其它平台退化为等价语义的托管实现 <see cref="CompareNatural"/>。
    /// 提供三档实例：
    /// - <see cref="Instance"/>：整串自然比较（适合单层列表或 GUI 展示排序）；
    /// - <see cref="DirectoryInstance"/>：按目录层级逐段自然比较（不剥离点号后缀，适合目录树如 Vol.1 / Vol.10）；
    /// - <see cref="FileInstance"/>：按目录层级逐段自然比较，末端文件先比较主干再比较扩展名。
    /// </summary>
    internal sealed class NaturalPathComparer : IComparer<string> {
        private enum PathCompareMode {
            Raw,
            DirectorySegments,
            FileSegments
        }

        public static readonly NaturalPathComparer Instance = new(PathCompareMode.Raw);
        public static readonly NaturalPathComparer DirectoryInstance = new(PathCompareMode.DirectorySegments);
        public static readonly NaturalPathComparer FileInstance = new(PathCompareMode.FileSegments);

        private static readonly char[] PathSeparators = ['/', '\\'];
        private readonly PathCompareMode _mode;

        private NaturalPathComparer(PathCompareMode mode) {
            _mode = mode;
        }

        public int Compare(string? x, string? y) {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return -1;
            if (y == null) return 1;

            return _mode switch {
                PathCompareMode.DirectorySegments => ComparePathSegments(x, y, stripLeafExtension: false),
                PathCompareMode.FileSegments => ComparePathSegments(x, y, stripLeafExtension: true),
                _ => CompareRaw(x, y)
            };
        }

        private static int CompareRaw(string x, string y) {
            return OperatingSystem.IsWindows()
                ? NativeMethods.StrCmpLogicalW(x, y)
                : CompareNatural(x, y);
        }

        /// <summary>
        /// 逐段比较路径（支持混用 '/' 与 '\'）。
        /// 按层级切分后，目录与兄弟目录不会因符号/数字优先级差异在树序上发生交叉；
        /// 文件模式下将末段拆分为主干与扩展名两项顺序键，保证严格弱序及跨平台一致。
        /// </summary>
        private static int ComparePathSegments(string x, string y, bool stripLeafExtension) {
            if (string.Equals(x, y, StringComparison.Ordinal)) {
                return 0;
            }

            string[] segsX = x.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);
            string[] segsY = y.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries);

            if (!stripLeafExtension) {
                int minLen = Math.Min(segsX.Length, segsY.Length);
                for (int i = 0; i < minLen; i++) {
                    int cmp = CompareRaw(segsX[i], segsY[i]);
                    if (cmp != 0) {
                        return cmp;
                    }
                }
                if (segsX.Length != segsY.Length) {
                    return segsX.Length.CompareTo(segsY.Length);
                }
                return string.CompareOrdinal(x, y);
            }

            // 文件比较模式：将每个路径映射为 [dir_0, ..., dir_{n-2}, stem(, ext)] 序列，保证严格弱序（可传递）
            var keysX = BuildFileComparisonKeys(segsX);
            var keysY = BuildFileComparisonKeys(segsY);
            int minKeys = Math.Min(keysX.Count, keysY.Count);
            for (int i = 0; i < minKeys; i++) {
                int cmp = CompareRaw(keysX[i], keysY[i]);
                if (cmp != 0) {
                    return cmp;
                }
            }
            if (keysX.Count != keysY.Count) {
                return keysX.Count.CompareTo(keysY.Count);
            }
            return string.CompareOrdinal(x, y);
        }

        private static List<string> BuildFileComparisonKeys(string[] segments) {
            if (segments.Length == 0) {
                return [];
            }

            var keys = new List<string>(segments.Length + 1);
            for (int i = 0; i < segments.Length - 1; i++) {
                keys.Add(segments[i]);
            }

            string leaf = segments[^1];
            int dot = leaf.LastIndexOf('.');
            if (dot >= 0) {
                keys.Add(leaf[..dot]);
                keys.Add(leaf[dot..]);
            }
            else {
                keys.Add(leaf);
            }
            return keys;
        }

        /// <summary>
        /// 托管版自然排序：逐段比较，连续数字段按数值大小而不是字符序比较。
        /// 语义对齐 StrCmpLogicalW —— 大小写不敏感、数字段整体比较、位数多者更大、
        /// 同位置下数字排在非数字之前（"a1" &lt; "ab"）。
        ///
        /// 声明为 internal 供单元测试直接覆盖：Windows 上 CompareRaw 会走系统 API，
        /// 托管分支在 Windows 开发机上默认不会执行到。
        /// </summary>
        internal static int CompareNatural(string x, string y) {
            int i = 0;
            int j = 0;

            while (i < x.Length && j < y.Length) {
                bool xIsDigit = char.IsAsciiDigit(x[i]);
                bool yIsDigit = char.IsAsciiDigit(y[j]);

                if (xIsDigit && yIsDigit) {
                    int byNumber = CompareNumberRun(x, ref i, y, ref j);
                    if (byNumber != 0) {
                        return byNumber;
                    }
                    continue;
                }

                // 同一位次上，数字段排在非数字段之前（与资源管理器一致）
                if (xIsDigit != yIsDigit) {
                    return xIsDigit ? -1 : 1;
                }

                char cx = char.ToUpperInvariant(x[i]);
                char cy = char.ToUpperInvariant(y[j]);
                if (cx != cy) {
                    return cx < cy ? -1 : 1;
                }
                i++;
                j++;
            }

            // 前缀相同：短的那个更小（"a" < "ab"）；在区分大小写的系统上对仅大小写不同的路径给出确定性次序
            int lengthCmp = (x.Length - i).CompareTo(y.Length - j);
            if (lengthCmp != 0) {
                return lengthCmp;
            }
            return PathContracts.Comparison == StringComparison.Ordinal
                ? string.CompareOrdinal(x, y)
                : 0;
        }

        /// <summary>
        /// 比较从 i / j 开始的连续数字段，并把两个游标推进到各自数字段的末尾。
        /// 先比有效位数（前导零不算），位数相同再逐字符比较，避免超长数字串溢出。
        /// </summary>
        private static int CompareNumberRun(string x, ref int i, string y, ref int j) {
            int xStart = i;
            int yStart = j;
            while (xStart < x.Length && x[xStart] == '0') xStart++;
            while (yStart < y.Length && y[yStart] == '0') yStart++;

            int xEnd = xStart;
            while (xEnd < x.Length && char.IsAsciiDigit(x[xEnd])) xEnd++;
            int yEnd = yStart;
            while (yEnd < y.Length && char.IsAsciiDigit(y[yEnd])) yEnd++;

            int xRunLength = xEnd - i;
            int yRunLength = yEnd - j;
            int xDigits = xEnd - xStart;
            int yDigits = yEnd - yStart;

            int result = xDigits != yDigits
                ? (xDigits < yDigits ? -1 : 1)
                : string.CompareOrdinal(x, xStart, y, yStart, xDigits);

            // 数值相同（"01" 与 "1"）时前导零多的一侧更小（对齐 StrCmpLogicalW）
            if (result == 0 && xRunLength != yRunLength) {
                result = yRunLength.CompareTo(xRunLength);
            }

            // 游标始终推进到整段末尾（含前导零），保证外层按原字符位置继续
            i = xEnd;
            j = yEnd;
            return result;
        }
    }
}
