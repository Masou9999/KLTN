using System;
using System.Linq;
using KLTN.Game.Presentation;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.U2D.Sprites;
using UnityEngine;
using UnityEngine.UI;

namespace KLTN.EditorTools
{
    /// <summary>Imports the token frames and wires the GameScene presentation group.</summary>
    public static class AttackTokenInstaller
    {
        private const string Art = "Assets/Art/UI/AttackToken/";
        private const string Audio = "Assets/Audio/SFX/AttackToken/";

        #region Installation

        [MenuItem("Tools/KLTN/Install Attack Token UI")]
        public static void Install()
        {
            AssetDatabase.Refresh();
            Sprite[] appear = ImportFrames("sword_appear_24.png");
            Sprite[] staying = ImportFrames("staying_sword_spritesheet_24.png");
            Sprite[] disappear = ImportFrames("sword_disappear_24.png");
            var scene = EditorSceneManager.OpenScene("Assets/Scenes/GameScene.unity");
            var banner = scene.GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<MatchTransitionBanner>(true))
                .Single();
            GameObject group = scene.GetRootGameObjects()
                .SingleOrDefault(root => root.name == "AttackTokenUI");
            if (group == null)
            {
                group = new GameObject("AttackTokenUI", typeof(RectTransform),
                    typeof(Canvas), typeof(CanvasScaler), typeof(AudioSource),
                    typeof(AttackTokenPresenter));
            }

            group.layer = LayerMask.NameToLayer("UI");
            Canvas canvas = group.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            MatchSorting.Apply(canvas, MatchSorting.Hud);
            CanvasScaler scaler = group.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            AudioSource source = group.GetComponent<AudioSource>();
            source.playOnAwake = false;
            source.loop = false;
            source.spatialBlend = 0f;

            var presenter = group.GetComponent<AttackTokenPresenter>();
            var data = new SerializedObject(presenter);
            SetReference(data, "selfToken", CreateToken(group, "SelfToken", -140f));
            SetReference(data, "opponentToken", CreateToken(group, "OpponentToken", 135f));
            SetFrames(data, "appearFrames", appear);
            SetFrames(data, "stayingFrames", staying);
            SetFrames(data, "disappearFrames", disappear);
            SetReference(data, "sfxSource", source);
            SetReference(data, "appearSound", ImportSound("sfx_appear.wav"));
            SetReference(data, "disappearSound", ImportSound("sfx_disappear.wav"));
            data.ApplyModifiedPropertiesWithoutUndo();

            var bannerData = new SerializedObject(banner);
            SetReference(bannerData, "attackToken", presenter);
            bannerData.ApplyModifiedPropertiesWithoutUndo();
            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            AssetDatabase.SaveAssets();
            Debug.Log("Attack token installed: 120x120, HUD 400, 24 frames per state.");
        }

        #endregion

        #region Asset Import

        private static Sprite[] ImportFrames(string file)
        {
            string path = Art + file;
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Multiple;
            importer.maxTextureSize = 4096;
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.mipmapEnabled = false;
            importer.alphaIsTransparency = true;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.filterMode = FilterMode.Bilinear;
            importer.wrapMode = TextureWrapMode.Clamp;
            var settings = new TextureImporterSettings();
            importer.ReadTextureSettings(settings);
            settings.spriteMeshType = SpriteMeshType.FullRect;
            importer.SetTextureSettings(settings);

            var factory = new SpriteDataProviderFactories();
            factory.Init();
            var provider = factory.GetSpriteEditorDataProviderFromObject(importer);
            provider.InitSpriteEditorDataProvider();
            var previous = provider.GetSpriteRects().ToDictionary(rect => rect.name);
            var rects = new SpriteRect[24];
            for (int i = 0; i < rects.Length; i++)
            {
                string name = $"frame_{i:D2}";
                rects[i] = new SpriteRect
                {
                    name = name,
                    rect = new Rect(i % 6 * 512, (3 - i / 6) * 512, 512, 512),
                    alignment = SpriteAlignment.Center,
                    pivot = new Vector2(0.5f, 0.5f),
                    spriteID = previous.TryGetValue(name, out SpriteRect old)
                        ? old.spriteID : GUID.Generate(),
                };
            }
            provider.SetSpriteRects(rects);
            provider.GetDataProvider<ISpriteNameFileIdDataProvider>()
                .SetNameFileIdPairs(rects.Select(rect =>
                    new SpriteNameFileIdPair(rect.name, rect.spriteID)).ToList());
            provider.Apply();
            importer.SaveAndReimport();
            Sprite[] frames = AssetDatabase.LoadAllAssetsAtPath(path)
                .OfType<Sprite>().OrderBy(sprite => sprite.name, StringComparer.Ordinal)
                .ToArray();
            if (frames.Length != 24) throw new InvalidOperationException(path);
            return frames;
        }

        private static AudioClip ImportSound(string file)
        {
            string path = Audio + file;
            var importer = (AudioImporter)AssetImporter.GetAtPath(path);
            AudioImporterSampleSettings settings = importer.defaultSampleSettings;
            settings.loadType = AudioClipLoadType.DecompressOnLoad;
            settings.compressionFormat = AudioCompressionFormat.PCM;
            settings.sampleRateSetting = AudioSampleRateSetting.PreserveSampleRate;
            importer.defaultSampleSettings = settings;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<AudioClip>(path);
        }

        #endregion

        #region Scene Helpers

        private static Image CreateToken(GameObject group, string name, float y)
        {
            Transform existing = group.transform.Find(name);
            if (existing != null) return existing.GetComponent<Image>();
            var token = new GameObject(name, typeof(RectTransform), typeof(Image));
            token.layer = group.layer;
            token.transform.SetParent(group.transform, false);
            var rect = (RectTransform)token.transform;
            rect.anchorMin = rect.anchorMax = new Vector2(1f, 0.5f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.anchoredPosition = new Vector2(-180f, y);
            rect.sizeDelta = new Vector2(120f, 120f);
            var image = token.GetComponent<Image>();
            image.raycastTarget = false;
            image.preserveAspect = true;
            image.enabled = false;
            return image;
        }

        private static void SetReference(SerializedObject target, string field,
            UnityEngine.Object value)
        {
            target.FindProperty(field).objectReferenceValue = value;
        }

        private static void SetFrames(SerializedObject target, string field, Sprite[] frames)
        {
            SerializedProperty array = target.FindProperty(field);
            array.arraySize = frames.Length;
            for (int i = 0; i < frames.Length; i++)
            {
                array.GetArrayElementAtIndex(i).objectReferenceValue = frames[i];
            }
        }

        #endregion
    }
}
