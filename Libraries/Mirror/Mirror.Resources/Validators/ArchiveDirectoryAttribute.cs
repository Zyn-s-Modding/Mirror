using System.ComponentModel.DataAnnotations;
using System.IO;

using Mirror.Resources.Framework.Base;

namespace Mirror.Resources.Validators;

public class ArchiveDirectoryAttribute : ValidationAttribute
{
    protected override ValidationResult? IsValid(object? value, ValidationContext validationContext)
    {
        if (value is not string directory || directory.Length == 0)
        {
            return new ValidationResult("Archive directory is required.");
        }

        if (!Directory.Exists(directory))
        {
            return new ValidationResult("Archive directory must exist.");
        }

        /* Packed content, or a build cooked without packaging that keeps its content as loose files */
        return LooseContent.HasContainers(directory) || LooseContent.FindRoot(directory) is not null
            ? ValidationResult.Success
            : new ValidationResult("Archive directory is missing game files: either containers (*.pak, *.sig, .ucas, .utoc) or a cooked project with loose content (<Project>/<Project>.uproject and <Project>/Content).");
    }
}
