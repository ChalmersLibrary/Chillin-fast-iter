using Chalmers.ILL.MediaItems;
using Chalmers.ILL.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Net.Http.Headers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Authorization;

namespace Chalmers.ILL.Controllers.SurfaceControllers
{
    [Authorize]
    public class MediaItemSurfaceController : Controller
    {
        private IMediaItemManager _mediaItemManager;

        public MediaItemSurfaceController(IMediaItemManager mediaItemManager)
        {
            _mediaItemManager = mediaItemManager;
        }

        [HttpGet]
        [AllowViewer]
        public ActionResult GetMediaItem(string id)
        {
            ActionResult res = Json(new ResultResponse(false, "Unknown error."));

            try
            {
                var storedMediaItem = _mediaItemManager.GetOne(id);
                if (storedMediaItem != null)
                {
                    var inlineType = InlineContentType(storedMediaItem.ContentType);
                    var disposition = new ContentDispositionHeaderValue(inlineType != null ? "inline" : "attachment");
                    disposition.SetHttpFileName(storedMediaItem.Name ?? "bilaga");
                    Response.Headers["Content-Disposition"] = disposition.ToString();
                    Response.Headers["X-Content-Type-Options"] = "nosniff";
                    res = File(storedMediaItem.Data, inlineType ?? "application/octet-stream");
                }
                else
                {
                    res = Json(new ResultResponse(false, "Couldn't find stored media item with ID = " + id + "."));
                }
            }
            catch (Exception e)
            {
                res = Json(new ResultResponse(false, "Error: " + e.Message));
            }

            return res;
        }

        // The stored Content-Type of an attachment is chosen outside the library (the sender of a
        // mail, or the server behind ImportFromUrl). Only these types are shown in the browser;
        // everything else is served as a download, so it never renders on this origin.
        private static readonly HashSet<string> TypesShownInline = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "application/pdf", "image/png", "image/jpeg", "image/gif", "image/tiff", "image/bmp", "image/webp", "text/plain",
        };

        private static string InlineContentType(string stored)
        {
            if (!MediaTypeHeaderValue.TryParse(stored, out var parsed) || !TypesShownInline.Contains(parsed.MediaType.Value))
            {
                return null;
            }

            var mediaType = parsed.MediaType.Value.ToLowerInvariant();
            return parsed.Charset.HasValue ? mediaType + "; charset=" + parsed.Charset.Value : mediaType;
        }
    }
}