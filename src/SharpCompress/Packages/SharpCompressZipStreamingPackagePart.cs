using System;
using System.IO;
using SharpCompress.Writers.Zip;

namespace SharpCompress.Packages
{
    internal class SharpCompressZipStreamingPackagePart : System.IO.Packaging.PackagePart
    {
        private readonly SharpCompressZipPackage _package;
        private readonly ZipWriter _writer;
        private readonly string _contentType;
        private readonly System.IO.Packaging.CompressionOption _compressionOption;
        private readonly string _key;

        public SharpCompressZipStreamingPackagePart(SharpCompressZipPackage package, ZipWriter writer, Uri uri, string contentType, System.IO.Packaging.CompressionOption compressionOption, string key)
            : base(package, uri, contentType, compressionOption)
        {
            _package = package;
            _writer = writer;
            _contentType = contentType;
            _compressionOption = compressionOption;
            _key = key;
        }

        protected override Stream GetStreamCore(FileMode mode, FileAccess access)
        {
            if (access == FileAccess.Write || access == FileAccess.ReadWrite)
            {
                var entryOptions = new ZipWriterEntryOptions();
                switch (_compressionOption)
                {
                    case System.IO.Packaging.CompressionOption.NotCompressed:
                        entryOptions.CompressionType = Common.CompressionType.None;
                        entryOptions.CompressionLevel = 0;
                        break;
                    case System.IO.Packaging.CompressionOption.Maximum:
                        entryOptions.CompressionType = Common.CompressionType.Deflate;
                        entryOptions.CompressionLevel = 9;
                        break;
                    case System.IO.Packaging.CompressionOption.Fast:
                        entryOptions.CompressionType = Common.CompressionType.Deflate;
                        entryOptions.CompressionLevel = 1;
                        break;
                    case System.IO.Packaging.CompressionOption.SuperFast:
                        entryOptions.CompressionType = Common.CompressionType.Deflate;
                        entryOptions.CompressionLevel = 0;
                        break;
                    case System.IO.Packaging.CompressionOption.Normal:
                    default:
                        entryOptions.CompressionType = Common.CompressionType.Deflate;
                        // If package specified a default compression level, use it to favor speed vs size.
                        // Respect package-level default compression level when provided.
                        // Do NOT interpret 0 as "NotCompressed" here; CompressionOption.NotCompressed
                        // must be used to explicitly request no compression.
                        if (_package is SharpCompressZipPackage pkg && pkg.DefaultCompressionLevel.HasValue)
                        {
                            entryOptions.CompressionLevel = pkg.DefaultCompressionLevel.Value;
                        }
                        else
                        {
                            entryOptions.CompressionLevel = null;
                        }
                        break;
                }

                return _writer.WriteToStream(_key, entryOptions);
            }

            throw new NotSupportedException("Streaming package parts only support writing in streaming creation mode.");
        }
    }
}
