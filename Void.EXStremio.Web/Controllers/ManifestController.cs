using Microsoft.AspNetCore.Mvc;
using Void.EXStremio.Web.Models;

namespace Void.EXStremio.Web.Controllers {
    [ApiController]
    public class ManifestController : Controller {
        static readonly Manifest manifest = new Manifest {
            Id = "void.exstremio",
            Version = "0.0.1",
#if !DEBUG
            Name = "EXStremio",
#else
            Name = "EXStremio (DEBUG)",
#endif
            Resources = ["stream"],
            IdPrefixes = ["tt"],
            Types = ["movie", "series"],
            Catalogs = []
        };

        [Route("manifest.json")]
        [HttpGet]
        public JsonResult Get() {
            return new JsonResult(manifest);
        }
    }
}
