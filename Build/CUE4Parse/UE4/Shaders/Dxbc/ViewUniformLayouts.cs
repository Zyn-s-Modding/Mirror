// Mirror addition to CUE4Parse (compiled in through Directory.Build.targets, the submodule is untouched).
using System.Linq;
using CUE4Parse.UE4.Versions;

namespace CUE4Parse.UE4.Shaders.Dxbc;

/* The View uniform buffer of every engine release from 4.16 on. A cooked shader keeps no reflection, so
 * it reads View by row and component, and which member that is changes from one minor version to the next.
 * The tables are generated from each release's SceneView.h (Build/ShaderLayouts/generate-view-layout.py);
 * 4.16 and 5.7 were checked against real cooks and keep their adjustments. A game is given its own
 * version's table, or the closest earlier one for a version between releases. */
public static class ViewUniformLayouts
{
    private static readonly (EGame Game, UniformLayout Layout)[] Known =
    [
        (EGame.GAME_UE4_16, ViewUniformLayout416.Layout),
        (EGame.GAME_UE4_17, ViewUniformLayout417.Layout),
        (EGame.GAME_UE4_18, ViewUniformLayout418.Layout),
        (EGame.GAME_UE4_19, ViewUniformLayout419.Layout),
        (EGame.GAME_UE4_20, ViewUniformLayout420.Layout),
        (EGame.GAME_UE4_21, ViewUniformLayout421.Layout),
        (EGame.GAME_UE4_22, ViewUniformLayout422.Layout),
        (EGame.GAME_UE4_23, ViewUniformLayout423.Layout),
        (EGame.GAME_UE4_24, ViewUniformLayout424.Layout),
        (EGame.GAME_UE4_25, ViewUniformLayout425.Layout),
        (EGame.GAME_UE4_26, ViewUniformLayout426.Layout),
        (EGame.GAME_UE4_27, ViewUniformLayout427.Layout),
        (EGame.GAME_UE5_0, ViewUniformLayout50.Layout),
        (EGame.GAME_UE5_1, ViewUniformLayout51.Layout),
        (EGame.GAME_UE5_2, ViewUniformLayout52.Layout),
        (EGame.GAME_UE5_3, ViewUniformLayout53.Layout),
        (EGame.GAME_UE5_4, ViewUniformLayout54.Layout),
        (EGame.GAME_UE5_5, ViewUniformLayout55.Layout),
        (EGame.GAME_UE5_6, ViewUniformLayout56.Layout),
        (EGame.GAME_UE5_7, new UniformLayout(ViewUniformLayout57.Members, ViewUniformLayout57.Resources))
    ];

    public static UniformLayout For(EGame game)
    {
        var layout = Known[0].Layout;
        foreach (var known in Known)
        {
            if (known.Game > game) break;
            layout = known.Layout;
        }
        return layout;
    }

    /* Whether a game came out before the first table (anything older is read with 4.16's) */
    public static bool IsKnown(EGame game) => game >= Known.First().Game;
}
