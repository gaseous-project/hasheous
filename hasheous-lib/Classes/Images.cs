using System.Data;
using Classes;
using hasheous_server.Models;
using ImageMagick;

namespace hasheous_server.Classes
{
    public class Images
    {
        static readonly Dictionary<string, string> supportedImages = new Dictionary<string, string>{
            { ".png", "image/png" },
            { ".jpg", "image/jpeg" },
            { ".jpeg", "image/jpeg" },
            { ".gif", "image/gif" },
            { ".bmp", "image/bmp" },
            { ".svg", "image/svg+xml" }
        };

        public async Task<string> AddImage(string fileName, byte[] bytes)
        {
            // check if it's a supported file type
            if (!supportedImages.ContainsKey(Path.GetExtension(fileName).ToLower()))
            {
                throw new Exception("File type not supported");
            }

            // check hash isn't already in the db and return the hash if it is
            string hash;
            using (var sha1 = new System.Security.Cryptography.SHA1CryptoServiceProvider())
            {
                hash = string.Concat(sha1.ComputeHash(bytes).Select(x => x.ToString("X2"))).ToUpperInvariant();
            }

            // save the image to disk
            string filePath = Path.Combine(Config.LibraryConfiguration.LibraryMetadataDirectory_HasheousImages, hash + Path.GetExtension(fileName));
            if (!Directory.Exists(Config.LibraryConfiguration.LibraryMetadataDirectory_HasheousImages))
            {
                Directory.CreateDirectory(Config.LibraryConfiguration.LibraryMetadataDirectory_HasheousImages);
            }
            await File.WriteAllBytesAsync(filePath, bytes);

            // upload the file to S3 if enabled
            if (Config.S3StorageConfiguration.Enabled)
            {
                var storageResolver = new StorageFallbackResolver();
                var uploadResult = await storageResolver.UploadLocalFileToS3Async(filePath, Config.S3StorageConfiguration.DefaultBucket, "HasheousImages/" + Path.GetFileName(filePath));
                if (uploadResult)
                {
                    File.Delete(filePath);
                    Logging.Log(Logging.LogType.Information, "Images", "Uploaded image " + Path.GetFileName(filePath) + " to S3.");
                }
                else
                {
                    // log the failure to upload to S3 - system will try again when Daily maintenance runs
                    Logging.Log(Logging.LogType.Warning, "Images", "Failed to upload image " + Path.GetFileName(filePath) + " to S3.");
                }
            }

            // return the hash
            return hash;
        }

        public async Task<ImageItem?> GetImage(string sha1hash)
        {
            // normalise the hash to uppercase as it is stored in uppercase
            sha1hash = sha1hash.ToUpperInvariant();

            // check if the image exists on disk first before querying the database
            var diskImage = Common.GetFileNameWithExtension(Config.LibraryConfiguration.LibraryMetadataDirectory_HasheousImages, sha1hash);
            if (diskImage != null)
            {
                string filePath = Path.Combine(Config.LibraryConfiguration.LibraryMetadataDirectory_HasheousImages, diskImage);
                if (File.Exists(filePath))
                {
                    return new ImageItem
                    {
                        Id = sha1hash,
                        content = await File.ReadAllBytesAsync(filePath),
                        mimeType = supportedImages[Path.GetExtension(diskImage)],
                        extension = Path.GetExtension(diskImage),
                        source = ImageItem.ImageSource.Disk
                    };
                }
            }

            // check s3 if enabled
            if (Config.S3StorageConfiguration.Enabled)
            {
                try
                {
                    var s3 = new S3StorageTools();
                    List<string> keys = await s3.FindKeysByNameAsync(Config.S3StorageConfiguration.DefaultBucket, "HasheousImages", sha1hash);
                    string? key = keys.FirstOrDefault();

                    if (key != null)
                    {
                        // image found - return an ImageItem minus the content as callers should redirect browsers to the target content
                        return new ImageItem
                        {
                            Id = sha1hash,
                            content = new byte[0],
                            mimeType = supportedImages[Path.GetExtension(key)],
                            extension = Path.GetExtension(key),
                            source = ImageItem.ImageSource.S3
                        };
                    }
                }
                catch (Exception ex)
                {
                    Logging.Log(Logging.LogType.Warning, "Images", "Failed to check S3 for image " + sha1hash + ": " + ex.Message);
                }
            }

            // if not found on disk, query the database - this shouldn't happen anymore, but we keep it for backward compatibility
            Database db = new Database(Database.databaseType.MySql, Config.DatabaseConfiguration.ConnectionString);
            string sql = "SELECT Content, Extension FROM Images WHERE Id=@id";
            DataTable data = await db.ExecuteCMDAsync(sql, new Dictionary<string, object>{
                { "id", sha1hash }
            });

            if (data.Rows.Count == 0)
            {
                return null;
            }
            else
            {
                ImageItem image = new ImageItem
                {
                    Id = sha1hash,
                    content = data.Rows[0]["Content"] as byte[],
                    mimeType = supportedImages[data.Rows[0]["Extension"] as string],
                    extension = data.Rows[0]["Extension"] as string
                };
                return image;
            }
        }

        public async Task<ImageItem?> GetOpenGraphImage(string sha1hash)
        {
            // normalise the hash to uppercase as it is stored in uppercase
            sha1hash = sha1hash.ToUpperInvariant();

            var image = await GetImage(sha1hash);
            if (image == null)
            {
                return null;
            }

            // if the content is from s3, we should fetch the actual content before generating the open graph image
            if (Config.S3StorageConfiguration.Enabled && image.source == ImageItem.ImageSource.S3)
            {
                try
                {
                    var s3 = new S3StorageTools();
                    string key = $"HasheousImages/{sha1hash}{image.extension}";
                    if (await s3.OpenReadStreamAsync(Config.S3StorageConfiguration.DefaultBucket, key) is S3ObjectStream stream)
                    {
                        try
                        {
                            await using var ms = new MemoryStream();
                            await stream.Stream.CopyToAsync(ms);
                            image.content = ms.ToArray();

                            // reset source to disk to avoid redirecting to S3 again
                            image.source = ImageItem.ImageSource.Disk;
                        }
                        catch
                        {
                            // failed to read from S3, reset source to disk
                            image.source = ImageItem.ImageSource.Disk;
                        }
                        finally
                        {
                            // ensure the stream is disposed even if an exception occurs
                            await stream.DisposeAsync();
                        }
                    }
                }
                catch
                {
                    // s3 is unavailable - we can't fetch the content, reset it to disk to avoid redirecting to S3 again
                    image.source = ImageItem.ImageSource.Disk;
                }
            }
            else if (image.source == ImageItem.ImageSource.S3)
            {
                // s3 is unavailable - we can't fetch the content, reset it to disk to avoid redirecting to S3 again
                image.source = ImageItem.ImageSource.Disk;
            }

            // return the generated open graph image
            image.content = GenerateOpenGraphCard(new MemoryStream(image.content), image.extension == ".svg");
            image.mimeType = "image/png";
            image.extension = ".png";

            return image;
        }

        private static byte[] GenerateOpenGraphCard(Stream coverArtStream, bool isSvg = false)
        {
            const uint canvasWidth = 1200;
            const uint canvasHeight = 630;
            const uint padding = 40;
            const uint maxForegroundWidth = canvasWidth - (padding * 2);
            const uint maxForegroundHeight = canvasHeight - (padding * 2);

            var readSettings = new MagickReadSettings
            {
                BackgroundColor = MagickColors.Transparent,
                Density = isSvg ? new Density(300, 300) : null
            };

            using var source = new MagickImage(coverArtStream, readSettings);

            // 1. Create the 1200 x 630 canvas (solid white for SVGs, blurred cover for raster images)
            IMagickImage<byte> canvas;
            if (isSvg)
            {
                canvas = new MagickImage(MagickColors.White, canvasWidth, canvasHeight);
            }
            else
            {
                source.AutoOrient();
                var blurredBg = source.Clone();
                blurredBg.Resize(new MagickGeometry(300, 158) { FillArea = true });
                blurredBg.Crop(300, 158, Gravity.Center);
                blurredBg.ResetPage();
                blurredBg.Blur(0, 8);
                blurredBg.Resize(canvasWidth, canvasHeight);
                blurredBg.Evaluate(Channels.RGB, EvaluateOperator.Multiply, 0.65);
                canvas = blurredBg;
            }

            using (canvas)
            {
                // 2. Scale the foreground to fit inside 1120 x 550 while preserving aspect ratio
                using var foreground = source.Clone();
                foreground.Resize(new MagickGeometry(maxForegroundWidth, maxForegroundHeight));

                // 3. Add a subtle drop shadow (lighter on white SVG backgrounds so it stays crisp)
                using var shadow = foreground.Clone();
                var shadowOpacity = isSvg ? new Percentage(25) : new Percentage(65);
                shadow.Shadow(0, 6, 10, shadowOpacity, MagickColors.Black);

                // 4. Composite shadow and foreground centered onto the canvas
                canvas.Composite(shadow, Gravity.Center, CompositeOperator.Over);
                canvas.Composite(foreground, Gravity.Center, CompositeOperator.Over);

                // 5. Encode as optimized PNG
                canvas.Format = MagickFormat.Png;
                canvas.Quality = 85;
                canvas.Strip();

                return canvas.ToByteArray();
            }
        }
    }
}