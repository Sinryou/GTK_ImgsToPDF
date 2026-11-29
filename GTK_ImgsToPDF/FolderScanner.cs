using ImgsToPDF.Shared;
using System.Diagnostics;

namespace GTK_ImgsToPDF {
    /// <summary>
    /// 文件系统与目录树扫描服务。
    /// 负责以非递归 DFS 显式栈遍历文件夹并过滤重解析点与受支持的图片类型，排序委托给共享的 <see cref="NaturalPathComparer"/>。
    /// </summary>
    internal static class FolderScanner {
        /// <summary>
        /// 检查指定文件夹中是否包含至少一张受支持的图片文件。
        /// 使用 EnumerateFiles 惰性枚举，遇到第一张有效图片即返回 true，避免全量遍历产生的性能损耗。
        /// </summary>
        public static bool ContainsSupportedImage(string directoryPath) {
            try {
                return Directory.EnumerateFiles(directoryPath)
                    .Any(f => ImageContracts.ImageExtensions.Contains(Path.GetExtension(f)));
            }
            catch (Exception ex) {
                Debug.WriteLine($"[ImgsToPDF] Failed to enumerate files in '{directoryPath}': {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// 递归遍历目录树，收集所有包含受支持图片的文件夹路径。
        /// 具备以下防御与优化能力：
        /// 1. 采用栈式迭代（DFS）代替方法递归，彻底规避极端目录层级下的栈溢出（StackOverflowException 不可捕获，会直接崩进程）；
        /// 2. 检查并跳过重解析点（ReparsePoint，如 NTFS Junction、符号链接），同时维护规范化路径的已访问集合，杜绝死循环；
        /// 3. 逐层捕获无权限/路径过长/IO 异常，遇到受限文件夹时跳过，避免整次扫描崩溃；
        /// 4. 仅收集实际包含图片的文件夹，过滤空目录与纯子目录容器 ——
        ///    否则每个空目录都会被拉起一个 Core 进程并生成一页空白 PDF。
        /// </summary>
        public static List<string> RecursiveFolder(string rootPath, CancellationToken cancellationToken = default) {
            var imageDirs = new List<string>();
            if (string.IsNullOrWhiteSpace(rootPath)) {
                return imageDirs;
            }

            DirectoryInfo rootDirInfo;
            try {
                rootDirInfo = new DirectoryInfo(Path.GetFullPath(rootPath));
                if (!rootDirInfo.Exists) {
                    return imageDirs;
                }
            }
            catch (Exception ex) {
                Debug.WriteLine($"[ImgsToPDF] Invalid root path '{rootPath}': {ex.Message}");
                return imageDirs;
            }

            // 去重语义必须与文件系统一致（见 PathContracts）：
            // Windows 上 "D:\Pics" 与 "d:\pics" 是同一目录，忽略大小写才不会重复处理；
            // Linux 上它们是两个真实目录，忽略大小写会把其中一份的图片静默丢掉。
            var visited = new HashSet<string>(PathContracts.Comparer);
            var stack = new Stack<DirectoryInfo>();
            stack.Push(rootDirInfo);

            while (stack.Count > 0) {
                cancellationToken.ThrowIfCancellationRequested();
                DirectoryInfo currentDir = stack.Pop();

                // 统一去除末尾路径分隔符，防止 "C:\Dir\" 与 "C:\Dir" 在 HashSet 中被视为不同路径
                string normalizedPath = currentDir.FullName.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar);

                if (!visited.Add(normalizedPath)) {
                    continue;
                }

                if (ContainsSupportedImage(currentDir.FullName)) {
                    imageDirs.Add(currentDir.FullName);
                }

                try {
                    foreach (DirectoryInfo childFolder in currentDir.EnumerateDirectories()) {
                        try {
                            // 跳过重解析点（符号链接、Junction 联接点等），防止死循环
                            if ((childFolder.Attributes & FileAttributes.ReparsePoint) != 0) {
                                Debug.WriteLine($"[ImgsToPDF] Skipped reparse point directory: '{childFolder.FullName}'");
                                continue;
                            }
                            stack.Push(childFolder);
                        }
                        catch (Exception ex) {
                            Debug.WriteLine($"[ImgsToPDF] Failed to inspect child directory '{childFolder.FullName}': {ex.Message}");
                        }
                    }
                }
                catch (Exception ex) {
                    Debug.WriteLine($"[ImgsToPDF] Skipped inaccessible subdirectories of '{currentDir.FullName}': {ex.Message}");
                }
            }

            // 排序只为让并发任务的启动顺序稳定；每个目录各出一份 PDF，顺序不影响产物内容
            imageDirs.Sort(NaturalPathComparer.Instance);
            return imageDirs;
        }
    }
}
