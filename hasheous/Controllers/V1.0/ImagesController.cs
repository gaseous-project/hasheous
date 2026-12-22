using System.Text.RegularExpressions;
using Classes;
using hasheous_server.Classes;
using hasheous_server.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace hasheous_server.Controllers.v1_0
{
    [ApiController]
    [Route("api/v{version:apiVersion}/[controller]/")]
    [ApiExplorerSettings(IgnoreApi = true)]
    [ApiVersion("1.0")]
    [Authorize]
    public class ImagesController : ControllerBase
    {
        public static readonly Regex ValidId = new("^[A-Fa-f0-9]{40}$", RegexOptions.Compiled);

        [MapToApiVersion("1.0")]
        [HttpGet]
        [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [Route("{Id}")]
        [Route("{Id}.png")]
        [ResponseCache(CacheProfileName = "MaxDays")]
        [AllowAnonymous]
        public async Task<IActionResult> GetImage(string Id)
        {
            Images images = new Images();

            // remove any file extension from the id
            Id = Id.Split('.')[0];

            Id = string.Join('/', (Id ?? string.Empty)
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));

            ImageItem? image;
            if (Id.StartsWith("og_"))
            {
                // validate the id against the regex - Id must be a SHA-1 hash
                if (!ValidId.IsMatch(Id.Substring(3)))
                {
                    return NotFound();
                }

                image = await images.GetOpenGraphImage(Id.Substring(3));
            }
            else
            {
                // validate the id against the regex - Id must be a SHA-1 hash
                if (!ValidId.IsMatch(Id))
                {
                    return NotFound();
                }

                image = await images.GetImage(Id);
            }

            if (image == null)
            {
                return NotFound();
            }
            else
            {
                // redirect to s3 if enabled and image.Source is s3
                if (Config.S3StorageConfiguration.Enabled && image.source == ImageItem.ImageSource.S3)
                {
                    string key = $"{image.Id}{image.extension}";
                    string url = $"{Config.S3StorageConfiguration.Host}/{Config.S3StorageConfiguration.DefaultBucket}/HasheousImages/{key}";
                    return Redirect(url);
                }

                System.Net.Mime.ContentDisposition cd = new System.Net.Mime.ContentDisposition
                {
                    FileName = image.Id + image.extension,
                    Inline = true
                };
                Response.Headers.Append(HeaderNames.ContentDisposition, cd.ToString());

                return File(image.content, image.mimeType);
            }
        }

        [MapToApiVersion("1.0")]
        [MapToApiVersion("1.1")]
        [HttpPost]
        [ProducesResponseType(typeof(List<IFormFile>), StatusCodes.Status200OK)]
        [RequestSizeLimit(long.MaxValue)]
        [Consumes("multipart/form-data")]
        [DisableRequestSizeLimit, RequestFormLimits(MultipartBodyLengthLimit = long.MaxValue, ValueLengthLimit = int.MaxValue)]
        [Authorize(Roles = "Admin, Moderator")]
        public async Task<IActionResult> UploadImage(IFormFile file)
        {
            Guid sessionid = Guid.NewGuid();

            string imageHash = "";

            if (file.Length > 0)
            {
                using (var ms = new MemoryStream())
                {
                    file.CopyTo(ms);
                    byte[] fileBytes = ms.ToArray();

                    Images images = new Images();
                    imageHash = await images.AddImage(file.FileName, fileBytes);
                }
            }

            return Ok(imageHash);
        }
    }
}