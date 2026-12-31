using System;
using System.IO;
using Walgelijk;
using Walgelijk.AssetManager;
using Walgelijk.Localisation;
#if ANDROID
using Walgelijk.SimpleDrawing;
#endif

namespace MIR;

/// <summary>
/// Steps for loading the game.
/// </summary>
public static class GameLoadingSteps
{
    /// <summary>
    /// Load all the flipbook textures.
    /// </summary>
    public static void LoadFlipbooks()
    {
        foreach (var bloodSpurt in Textures.BloodSpurts)
            _ = bloodSpurt.Asset.Value;

        foreach (var item in Textures.Muzzleflashes)
            _ = item.Value;
    }

    /// <summary>
    /// Load up the sounds.
    /// </summary>
    public static void PreloadAudio()
    {
        _ = Sounds.Empty; // this loads all sounds in the Sounds struct
    }

    /// <summary>
    /// Initialises the <see cref="BodyPartMaterialPool"/>.
    /// </summary>
    public static void PrefillMaterialPool()
    {
        for (int i = 0; i < 10; i++)
            BodyPartMaterialPool.Instance.Prefill();
    }

    /// <summary>
    /// Load animations.
    /// </summary>
    public static void PreloadAnimations()
    {
        _ = Animations.DeathByHeadshot.FromBehind;
    }

    /// <summary>
    /// Load the fonts.
    /// </summary>
    public static void PrepareFonts()
    {
        _ = Fonts.Inter;
        _ = Fonts.Toxigenesis;
        _ = Fonts.Oxanium;
    }

    /// <summary>
    /// Load textures.
    /// </summary>
    public static void PrepareTextures()
    {
        Assets.Load<Texture>("textures/backgrounds/background_opening.qoi");
        Assets.Load<Texture>("textures/red-black-gradient.png");
        Assets.Load<Texture>("textures/black-transparent-gradient.png");
        _ = Textures.UserInterface.Logo;

        foreach (var w in Registries.Weapons.GetAllValues())
        {
            Game.Main.Window.Graphics.Upload(w.BaseTexture.Value);
            Game.Main.Window.Graphics.Upload(WeaponThumbnailCache.Instance.Load(w));
        }

#if ANDROID
        PrewarmAndroidShaders();
#endif
    }

#if ANDROID
    /// <summary>
    /// Compiles and links all Walgelijk + MIR GLES 3.0 shaders up front on the GL thread during loading
    /// so zero shader-link micro-stutters occur mid-combat.
    /// </summary>
    private static void PrewarmAndroidShaders()
    {
        var g = Game.Main.Window.Graphics;
        void Warm(object obj)
        {
            try { g.Upload(obj); }
            catch (Exception ex) { Logger.Warn($"Shader prewarm skipped: {ex.Message}"); }
        }

        // Core Walgelijk built-in shaders
        Warm(Shader.Default);
        Warm(Material.DefaultTextured);
        Warm(DrawingMaterialCreator.DefaultShader);
        Warm(new Shader(BuiltInShaders.BatchVertex, BuiltInShaders.BatchFragment));
        Warm(new Shader(BuiltInShaders.WorldSpaceVertex, BuiltInShaders.Text.MsdfFragment));
        Warm(new Shader(BuiltInShaders.WorldSpaceVertex, BuiltInShaders.Text.SdfFragment));
        Warm(new Shader(BuiltInShaders.WorldSpaceVertex, BuiltInShaders.Text.BitmapFragment));

        // Character & combat shaders
        Warm(CharacterConstants.BodyPartShader);
        Warm(CharacterConstants.ApparelShader);
        Warm(DecalMaterialCreator.Instance.Load((1, Texture.White)));
        Warm(FlipbookMaterialCreator.LoadMaterialFor(Texture.White, 1, 1, 0, Colors.White, false, 0));

        // Level, background, door, and UI/post-process shaders
        Warm(Materials.RedPostProcessor);
        Warm(Materials.EditorBackground);
        Warm(Materials.TrainMovingBackground);
        Warm(Materials.AlphaClipDraw);
        Warm(Materials.BlurDraw);
        Warm(Materials.BlackToWhiteOutline);
        Warm(Materials.LoadingSpinningHead);

        var bgPair = BackgroundMaterialCache.Instance.Load(Texture.White);
        Warm(bgPair.bg);
        Warm(bgPair.fg);

        Warm(DoorMaterialPool.Instance.ForceCreateNew());
    }
#endif

    /// <summary>
    /// Load the player look or default it to the "grunt".
    /// </summary>
    public static void LoadPlayerLook()
    {
        Registries.Looks.Get("grunt").CopyTo(UserData.Instances.PlayerLook);

        if (File.Exists(UserData.Paths.PlayerLookFile))
        {
            try
            {
                var read = CharacterLookDeserialiser.Load(UserData.Paths.PlayerLookFile);
                read.CopyTo(UserData.Instances.PlayerLook);
            }
            catch (global::System.Exception e)
            {
                Logger.Error($"Failed to load player look: {e}");
            }
        }

        UserData.Instances.PlayerLook.Cosmetic = true;
    }
}
