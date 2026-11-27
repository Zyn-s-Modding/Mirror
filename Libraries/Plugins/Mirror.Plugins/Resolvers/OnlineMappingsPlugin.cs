using Mirror.Resources.Framework.Base;

namespace Mirror.Plugins.Resolvers;

/* A game whose current mappings are published somewhere Mirror can fetch them from.
 *
 * Only a profile the plugin matches asks it, so one game's mappings are never handed to another.
 * A profile no such plugin matches reads with the mappings it was given, or without any. */
public interface IOnlineMappingsPlugin : IPlugin
{
    /* The local path of the mappings to use for this profile when it names none of its own, or
     * null when there are none: fetched when the service answers, otherwise the newest already on disk */
    Task<string?> FetchMappingsAsync(BaseProfile profile, CancellationToken cancellationToken = default);
}
