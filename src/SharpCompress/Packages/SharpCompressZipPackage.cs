using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Packaging;
using System.Linq;
using System.Text;
using System.Xml;
using SharpCompress.Archives;
using SharpCompress.Archives.Zip;
using SharpCompress.Common;
using SharpCompress.Readers;
using SharpCompress.Writers;

namespace SharpCompress.Packages
{
    public class SharpCompressZipPackage : Package
    {
        private const string ContentTypesXmlName = "[Content_Types].xml";

        private ZipArchive _archive;
        private Stream _packageStream;
        private Dictionary<string, ZipArchiveEntry> _entryLookup = null!;
        private Dictionary<string, CompressionOption> _entryCompressionOptions = null!;
        private SharpCompress.Writers.Zip.ZipWriter? _streamingWriter;
        private bool _isStreamingCreation;
        private SharpCompressContentTypeHelper _contentTypeHelper;
        private bool _dirty = false;
        /// <summary>
        /// If set, this compression level will be used for entries created with CompressionOption.Normal
        /// when a specific compression level isn't provided. Lower values are faster (0-9 for Deflate).
        /// Null means use library default.
        /// </summary>
        public int? DefaultCompressionLevel { get; set; }

        // ---------------------------------------------------------
        // 静态工厂方法
        // ---------------------------------------------------------
        public static new Package Open(string path, FileMode mode = FileMode.Open, FileAccess access = FileAccess.Read, FileShare share = FileShare.Read)
        {
            var fs = new FileStream(path, mode, access, share);
            try
            {
                return new SharpCompressZipPackage(fs, access);
            }
            catch
            {
                fs.Dispose();
                throw;
            }
        }

        public static new Package Open(Stream stream, FileMode mode, FileAccess access)
        {
            return new SharpCompressZipPackage(stream, access);
        }

        public static Package Open(Stream stream, FileMode mode, FileAccess access, bool streaming)
        {
            var pkg = new SharpCompressZipPackage(stream, access);
            if (streaming)
            {
                pkg.EnableStreamingCreation();
            }
            return pkg;
        }

        // ---------------------------------------------------------
        // 构造函数
        // ---------------------------------------------------------
        private SharpCompressZipPackage(Stream stream, FileAccess access) : base(access)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));
            _packageStream = stream;

            var options = new ReaderOptions
            {
                ArchiveEncoding = new SharpCompress.Common.ArchiveEncoding { Default = Encoding.UTF8 },
                LeaveStreamOpen = true
            };

            try
            {
                if (stream.Length == 0 && (access == FileAccess.Write || access == FileAccess.ReadWrite))
                {
                    _archive = ZipArchive.Create();
                    // 开启流式写入模式，避免写入时拷贝到内存或临时文件
                    _isStreamingCreation = true;
                    _streamingWriter = new SharpCompress.Writers.Zip.ZipWriter(
                        stream,
                        new SharpCompress.Writers.Zip.ZipWriterOptions(new WriterOptions(CompressionType.Deflate) { LeaveStreamOpen = true })
                    );
                }
                else
                {
                    _archive = ZipArchive.Open(stream, options);
                }
            }
            catch (Exception ex)
            {
                throw new IOException("无法使用 SharpCompress 打开 Zip 包，请检查文件是否完整。", ex);
            }

            RebuildIndex();
            _contentTypeHelper = new SharpCompressContentTypeHelper(_archive, _entryLookup!);
        }

        public void EnableStreamingCreation()
        {
            if (!_isStreamingCreation)
            {
                _isStreamingCreation = true;
                if (_streamingWriter == null)
                {
                    _streamingWriter = new SharpCompress.Writers.Zip.ZipWriter(
                        _packageStream,
                        new SharpCompress.Writers.Zip.ZipWriterOptions(new WriterOptions(CompressionType.Deflate) { LeaveStreamOpen = true })
                    );
                }
            }
        }

        private void RebuildIndex()
        {
            _entryLookup = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            _entryCompressionOptions = new Dictionary<string, CompressionOption>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in _archive.Entries)
            {
                if (!entry.IsDirectory && entry.Key != null)
                {
                    string cleanKey = entry.Key.Replace('\\', '/');
                    _entryLookup[cleanKey] = entry;
                    // 默认：已存在的条目若为无压缩则标记为 NotCompressed，否则标记为 Normal
                    var co = entry.CompressionType == SharpCompress.Common.CompressionType.None ? CompressionOption.NotCompressed : CompressionOption.Normal;
                    _entryCompressionOptions[cleanKey] = co;
                }
            }
        }

        // ---------------------------------------------------------
        // Package 抽象基类实现
        // ---------------------------------------------------------

        protected override PackagePart? GetPartCore(Uri partUri)
        {
            string key = UriToKey(partUri);

            if (_entryLookup.TryGetValue(key, out var entry))
            {
                string contentType = _contentTypeHelper.GetContentType(partUri);
                return new SharpCompressZipPackagePart(this, entry, partUri, contentType);
            }
            return null;
        }

        protected override PackagePart[] GetPartsCore()
        {
            var parts = new List<PackagePart>();
            foreach (var kvp in _entryLookup)
            {
                if (kvp.Key.Equals(ContentTypesXmlName, StringComparison.OrdinalIgnoreCase))
                    continue;

                var uri = new Uri("/" + kvp.Key, UriKind.Relative);
                string contentType = _contentTypeHelper.GetContentType(uri);
                parts.Add(new SharpCompressZipPackagePart(this, kvp.Value, uri, contentType));
            }
            return parts.ToArray();
        }

        protected override PackagePart CreatePartCore(Uri partUri, string contentType, CompressionOption compressionOption)
        {
            string key = UriToKey(partUri);

            _contentTypeHelper.AddContentType(partUri, contentType);
            _dirty = true;

            if (_isStreamingCreation && _streamingWriter != null)
            {
                // In streaming creation we will write directly to the ZipWriter when GetStreamCore is called for write.
                return new SharpCompressZipStreamingPackagePart(this, _streamingWriter, partUri, contentType, compressionOption, key);
            }

            // Non-streaming: add an empty entry to the in-memory/archive representation
            var emptyStream = new MemoryStream();
            var entry = _archive.AddEntry(key, emptyStream, 0);

            _entryLookup[key] = entry;
            _entryCompressionOptions[key] = compressionOption;

            return new SharpCompressZipPackagePart(this, entry, partUri, contentType, compressionOption);
        }

        protected override void DeletePartCore(Uri partUri)
        {
            string key = UriToKey(partUri);
            if (_entryLookup.TryGetValue(key, out var entry))
            {
                _archive.RemoveEntry(entry);
                _entryLookup.Remove(key);
                _entryCompressionOptions.Remove(key);
                _contentTypeHelper.DeleteContentType(partUri);
                _dirty = true;
            }
        }

        protected override void FlushCore()
        {
            if (FileOpenAccess == FileAccess.Read)
                return;

            if (_dirty || _contentTypeHelper.IsDirty)
            {
                // If streaming creation is enabled we need to ensure the content types are written into the archive as a normal entry
                if (_isStreamingCreation && _streamingWriter != null)
                {
                    _contentTypeHelper.SaveToWriter(_streamingWriter);
                    // Finalize the streaming writer so that the central directory is written and the archive becomes a valid zip
                    _streamingWriter.Dispose();
                    // Ensure OS buffers are flushed so subsequent ZipArchive.Open reads a complete central directory
                    try { _packageStream.Flush(); } catch { }
                    _streamingWriter = null;
                    _isStreamingCreation = false;

                    // Re-open the archive for random access so future modifications operate on the in-memory archive
                    _packageStream.Position = 0;
                    var options = new ReaderOptions { ArchiveEncoding = new SharpCompress.Common.ArchiveEncoding { Default = Encoding.UTF8 }, LeaveStreamOpen = true };
                    _archive = ZipArchive.Open(_packageStream, options);
                    RebuildIndex();
                    // We've just finalized the stream and opened the archive for reading;
                    // do not perform a full rewrite in the same Flush call (would truncate the stream we just read from).
                    return;
                }
                else
                {
                    _contentTypeHelper.SaveToArchive(_archive);
                }
                _dirty = false;
            }

            if (!_isStreamingCreation && _packageStream.CanWrite && _packageStream.CanSeek)
            {
                // Non-streaming: write all entries into a fresh archive stream
                _packageStream.Position = 0;
                _packageStream.SetLength(0);

                using (var writer = new SharpCompress.Writers.Zip.ZipWriter(
                    _packageStream,
                    new SharpCompress.Writers.Zip.ZipWriterOptions(
                        new SharpCompress.Writers.WriterOptions(SharpCompress.Common.CompressionType.Deflate) { LeaveStreamOpen = true }
                    )
                ))
                {
                    // Write all entries currently in the archive
                    foreach (var kvp in _entryLookup)
                    {
                        var key = kvp.Key;
                        var entry = kvp.Value;
                        if (entry.IsDirectory)
                        {
                            writer.WriteDirectory(key, entry.LastModifiedTime);
                        }
                        else
                        {
                            // Determine zip entry options based on stored CompressionOption
                            var entryOptions = new SharpCompress.Writers.Zip.ZipWriterEntryOptions();
                            if (_entryCompressionOptions != null && _entryCompressionOptions.TryGetValue(key, out var co))
                            {
                                switch (co)
                                {
                                    case CompressionOption.NotCompressed:
                                        entryOptions.CompressionType = SharpCompress.Common.CompressionType.None;
                                        entryOptions.CompressionLevel = 0;
                                        break;
                                    case CompressionOption.Maximum:
                                        entryOptions.CompressionType = SharpCompress.Common.CompressionType.Deflate;
                                        entryOptions.CompressionLevel = 9;
                                        break;
                                    case CompressionOption.Fast:
                                        entryOptions.CompressionType = SharpCompress.Common.CompressionType.Deflate;
                                        entryOptions.CompressionLevel = 1;
                                        break;
                                    case CompressionOption.SuperFast:
                                        entryOptions.CompressionType = SharpCompress.Common.CompressionType.Deflate;
                                        entryOptions.CompressionLevel = 0;
                                        break;
                                    case CompressionOption.Normal:
                                    default:
                                        entryOptions.CompressionType = SharpCompress.Common.CompressionType.Deflate;
                                        // Respect package-level default compression level when provided.
                                        // Do NOT interpret 0 as "NotCompressed" here; callers should pass
                                        // CompressionOption.NotCompressed to request no compression.
                                        if (DefaultCompressionLevel.HasValue)
                                        {
                                            entryOptions.CompressionLevel = DefaultCompressionLevel.Value;
                                        }
                                        else
                                        {
                                            entryOptions.CompressionLevel = null;
                                        }
                                        break;
                                }
                            }

                            using (var entryStream = entry.OpenEntryStream())
                            {
                                writer.Write(key, entryStream, entryOptions);
                            }
                        }
                    }
                }

                _packageStream.Flush();
            }
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                if (disposing)
                {
                    if (FileOpenAccess != FileAccess.Read && _dirty)
                    {
                        Flush();
                    }

                    if (_isStreamingCreation && _streamingWriter != null)
                    {
                        // Ensure content types written and then close the writer to write central directory
                        if (_contentTypeHelper.IsDirty)
                        {
                            _contentTypeHelper.SaveToWriter(_streamingWriter);
                        }
                        _streamingWriter.Dispose();
                        try { _packageStream.Flush(); } catch { }
                        _streamingWriter = null;
                    }

                    _archive?.Dispose();
                    _packageStream?.Dispose();
                }
            }
            finally
            {
                base.Dispose(disposing);
            }
        }

        private string UriToKey(Uri uri)
        {
            return uri.OriginalString.Replace('\\', '/').TrimStart('/');
        }

        internal void UpdateEntry(ZipArchiveEntry oldEntry, Stream newContentStream)
        {
            string key = oldEntry.Key ?? throw new InvalidOperationException("Entry key is null during update.");
            _archive.RemoveEntry(oldEntry);

            // 尝试避免不必要的内存复制：如果 newContentStream 是 MemoryStream，
            // 我们可以用其内部缓冲区创建一个新的 MemoryStream（不拷贝数据）并传递给 Archive。
            // 这能显著降低大文件写入时的内存和复制开销。
            Stream newEntryStream;
            long length;
            if (newContentStream is MemoryStream ms)
            {
                try
                {
                    // 使用底层 buffer 创建一个只读的 MemoryStream，避免数据拷贝
                    var buf = ms.GetBuffer();
                    length = ms.Length;
                    // 使用底层 buffer 创建一个只读的 MemoryStream，避免数据拷贝
                    newEntryStream = new MemoryStream(buf, 0, (int)length, writable: false, publiclyVisible: true);
                }
                catch (UnauthorizedAccessException)
                {
                    // GetBuffer 可能会抛出（如果底层不可见），回退到拷贝
                    ms.Position = 0;
                    var persistentStream = new MemoryStream();
                    ms.CopyTo(persistentStream);
                    persistentStream.Position = 0;
                    newEntryStream = persistentStream;
                    length = persistentStream.Length;
                }
            }
            else
            {
                // 非 MemoryStream 回退到拷贝
                var persistentStream = new MemoryStream();
                newContentStream.Position = 0;
                newContentStream.CopyTo(persistentStream);
                persistentStream.Position = 0;
                newEntryStream = persistentStream;
                length = persistentStream.Length;
            }

            var newEntry = _archive.AddEntry(key, newEntryStream, length);

            string cleanKey = key.Replace('\\', '/');
            _entryLookup[cleanKey] = newEntry;
            _dirty = true;
        }
    }

    public class SharpCompressZipPackagePart : PackagePart
    {
        private readonly ZipArchiveEntry _entry;
        private readonly SharpCompressZipPackage _package;

        public SharpCompressZipPackagePart(SharpCompressZipPackage package, ZipArchiveEntry entry, Uri uri, string contentType, CompressionOption compressionOption = CompressionOption.Normal)
            : base(package, uri, contentType, compressionOption)
        {
            _package = package;
            _entry = entry;
        }

        protected override Stream GetStreamCore(FileMode mode, FileAccess access)
        {
            if (access == FileAccess.Read)
            {
                var rawStream = _entry.OpenEntryStream();
                return new SharpCompressZipStream(rawStream, _entry.Size);
            }

            if (access == FileAccess.Write || access == FileAccess.ReadWrite)
            {
                var memStream = new MemoryStream();

                if (mode == FileMode.Open || mode == FileMode.OpenOrCreate)
                {
                    using (var source = _entry.OpenEntryStream())
                    {
                        source.CopyTo(memStream);
                    }
                    memStream.Position = 0;
                }

                return new PackageEntryWriteStream(memStream, (stream) => {
                    _package.UpdateEntry(_entry, stream);
                });
            }

            throw new NotSupportedException($"不支持的访问模式: {access}");
        }
    }

    public class SharpCompressZipStream : Stream
    {
        private readonly Stream _baseStream;
        private readonly long _expectedLength;
        private long _position;

        public SharpCompressZipStream(Stream baseStream, long expectedLength)
        {
            _baseStream = baseStream;
            _expectedLength = expectedLength;
            _position = 0;
        }

        public new void CopyTo(Stream destination) => CopyTo(destination, 1024 * 1024);

        public new void CopyTo(Stream destination, int bufferSize)
        {
            byte[] buffer = new byte[1024 * 1024];
            int read;
            while ((read = this.Read(buffer, 0, buffer.Length)) > 0)
            {
                destination.Write(buffer, 0, read);
            }
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;

        public override long Length => _expectedLength;

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException("Zip流不支持设置位置");
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = _baseStream.Read(buffer, offset + totalRead, count - totalRead);
                if (read == 0)
                {
                    break;
                }
                totalRead += read;
            }
            _position += totalRead;
            return totalRead;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _baseStream.Dispose();
            base.Dispose(disposing);
        }
    }

    internal class PackageEntryWriteStream : MemoryStream
    {
        private readonly Action<MemoryStream> _onClose;
        private bool _isClosed;

        public PackageEntryWriteStream(MemoryStream initialContent, Action<MemoryStream> onClose)
        {
            if (initialContent != null)
            {
                initialContent.Position = 0;
                initialContent.CopyTo(this);
                this.Position = 0;
            }
            _onClose = onClose;
        }

        public PackageEntryWriteStream(Action<MemoryStream> onClose)
        {
            _onClose = onClose;
        }

        protected override void Dispose(bool disposing)
        {
            if (!_isClosed && disposing)
            {
                _isClosed = true;
                this.Position = 0;
                _onClose?.Invoke(this);
            }
            // 不要调用 base.Dispose(disposing)，因为我们希望底层的 buffer 在回调中仍然可用
            // 或者，我们可以依赖 _onClose 里处理完数据后再彻底释放
            // 但 MemoryStream.Dispose 其实主要是清除 buffer，如果我们在 _onClose 里已经 copy 走了数据，这里再 dispose 也没问题
            // 之前的错误是因为 _onClose 还没跑完（或者跑完了但引用的是同一个已关闭的流），SharpCompress 稍后去读它时它已经关了

            // 修正策略：在 UpdateEntry 里我们会 Deep Copy，所以这里可以安全关闭
            base.Dispose(disposing);
        }
    }

    internal class SharpCompressContentTypeHelper
    {
        private const string ContentTypesXmlName = "[Content_Types].xml";
        private const string DefaultContentType = "application/octet-stream";

        private readonly Dictionary<string, string> _defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public bool IsDirty { get; private set; }

        public SharpCompressContentTypeHelper(ZipArchive archive, Dictionary<string, ZipArchiveEntry> entryLookup)
        {
            if (entryLookup.TryGetValue(ContentTypesXmlName, out var entry))
            {
                try
                {
                    using (var stream = entry.OpenEntryStream())
                    using (var reader = XmlReader.Create(stream))
                    {
                        while (reader.Read())
                        {
                            if (reader.NodeType == XmlNodeType.Element)
                            {
                                if (reader.Name == "Default")
                                {
                                    string? ext = reader.GetAttribute("Extension");
                                    string? type = reader.GetAttribute("ContentType");
                                    if (ext != null && type != null)
                                        _defaults[ext] = type;
                                }
                                else if (reader.Name == "Override")
                                {
                                    string? partName = reader.GetAttribute("PartName");
                                    string? type = reader.GetAttribute("ContentType");
                                    if (partName != null && type != null)
                                        _overrides[partName] = type;
                                }
                            }
                        }
                    }
                }
                catch { /* 忽略解析错误 */ }
            }
        }

        public string GetContentType(Uri partUri)
        {
            string partName = partUri.OriginalString;
            if (_overrides.TryGetValue(partName, out var type))
                return type;

            string ext = Path.GetExtension(partName).TrimStart('.');
            if (_defaults.TryGetValue(ext, out type))
                return type;

            return DefaultContentType;
        }

        public void AddContentType(Uri partUri, string contentType)
        {
            _overrides[partUri.OriginalString] = contentType;
            IsDirty = true;
        }

        public void DeleteContentType(Uri partUri)
        {
            if (_overrides.Remove(partUri.OriginalString))
                IsDirty = true;
        }

        public void SaveToArchive(ZipArchive archive)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            sb.AppendLine("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
            foreach (var kvp in _defaults)
                sb.AppendFormat("  <Default Extension=\"{0}\" ContentType=\"{1}\" />\n", kvp.Key, kvp.Value);
            foreach (var kvp in _overrides)
                sb.AppendFormat("  <Override PartName=\"{0}\" ContentType=\"{1}\" />\n", kvp.Key, kvp.Value);
            sb.AppendLine("</Types>");

            var existing = archive.Entries.FirstOrDefault(e => e.Key != null && e.Key.Equals(ContentTypesXmlName, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                archive.RemoveEntry(existing);
            }

            var bytes = Encoding.UTF8.GetBytes(sb.ToString());
            var ms = new MemoryStream(bytes);
            archive.AddEntry(ContentTypesXmlName, ms, bytes.Length);
        }

        public void SaveToWriter(SharpCompress.Writers.Zip.ZipWriter writer)
        {
            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
            sb.AppendLine("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
            foreach (var kvp in _defaults)
                sb.AppendFormat("  <Default Extension=\"{0}\" ContentType=\"{1}\" />\n", kvp.Key, kvp.Value);
            foreach (var kvp in _overrides)
                sb.AppendFormat("  <Override PartName=\"{0}\" ContentType=\"{1}\" />\n", kvp.Key, kvp.Value);
            sb.AppendLine("</Types>");

            var bytes = Encoding.UTF8.GetBytes(sb.ToString());
            using var ms = new MemoryStream(bytes, writable: false);
            var entryOptions = new SharpCompress.Writers.Zip.ZipWriterEntryOptions { CompressionType = SharpCompress.Common.CompressionType.Deflate };
            writer.Write(ContentTypesXmlName, ms, entryOptions);
        }
    }
}
