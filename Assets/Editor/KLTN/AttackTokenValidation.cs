using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using KLTN.Game.Domain;
using KLTN.Game.Networking;
using KLTN.Game.Presentation;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;

namespace KLTN.EditorTools
{
    /// <summary>Checks imported assets and token/banner sequencing without a server.</summary>
    public static class AttackTokenValidation
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private static int checks;

        [MenuItem("Tools/KLTN/Validate Attack Token UI")]
        public static void Validate()
        {
            var scene = EditorSceneManager.OpenScene("Assets/Scenes/GameScene.unity");
            var token = scene.GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<AttackTokenPresenter>(true))
                .Single();
            var banner = scene.GetRootGameObjects()
                .SelectMany(root => root.GetComponentsInChildren<MatchTransitionBanner>(true))
                .Single();
            checks = 0;
            Assert(Get<AttackTokenPresenter>(banner, "attackToken") == token, "banner link");
            Canvas canvas = token.GetComponent<Canvas>();
            Assert(canvas.sortingLayerName == MatchSorting.Hud
                && canvas.sortingOrder == MatchSorting.Order(MatchSorting.Hud), "HUD sorting");
            foreach (string field in new[] { "selfToken", "opponentToken" })
            {
                Image image = Get<Image>(token, field);
                Assert(image.rectTransform.sizeDelta == new Vector2(120, 120), field + " size");
                Assert(!image.raycastTarget, field + " raycast");
            }
            foreach (string field in new[] { "appearFrames", "stayingFrames", "disappearFrames" })
            {
                Sprite[] frames = Get<Sprite[]>(token, field);
                Assert(frames.Length == 24 && frames.All(sprite => sprite != null), field);
                for (int i = 0; i < 24; i++)
                {
                    Assert(frames[i].rect == new Rect(i % 6 * 512,
                        (3 - i / 6) * 512, 512, 512), field + " grid " + i);
                }
            }
            Assert(Mathf.Abs(Get<AudioClip>(token, "appearSound").length - 0.63725f)
                < 0.001f, "appear audio duration");
            Assert(Mathf.Abs(Get<AudioClip>(token, "disappearSound").length - 0.61075f)
                < 0.001f, "disappear audio duration");

            // Avoid playback in Edit Mode; observe the actual one-shot cue latch.
            Set(token, "sfxSource", null);
            token.HideImmediately();
            token.BeginRound(1, 0, 0);
            Advance(token, 0.359f);
            Assert(!Get<bool>(token, "soundPlayed"), "appear silent through frame 6");
            Advance(token, 0.002f);
            Assert(token.CurrentFrame == 6 && Get<bool>(token, "soundPlayed"),
                "appear cue at frame 7");
            Advance(token, 1.08f);
            Assert(token.State == AttackTokenPresenter.PlaybackState.Staying, "appear to loop");
            token.BeginRound(1, 0, 0);
            Assert(!token.IsPlaying, "duplicate round does not replay");
            IEnumerator exit = token.DisappearBeforeRound(2);
            Assert(exit.MoveNext(), "exit must wait");
            Advance(token, 0.719f);
            Assert(!Get<bool>(token, "soundPlayed"), "disappear silent through frame 12");
            Advance(token, 0.002f);
            Assert(token.CurrentFrame == 12 && Get<bool>(token, "soundPlayed"),
                "disappear cue at frame 13");
            Advance(token, 0.72f);
            Assert(!exit.MoveNext() && !Get<Image>(token, "selfToken").enabled,
                "old owner hidden before entry");
            token.BeginRound(2, 1, 0);
            Assert(Get<Image>(token, "opponentToken").enabled, "opponent POV");
            Advance(token, 1.45f);

            var snapshot = new MatchSnapshotDto { roundNumber = 2, attackTokenOwner = 1,
                viewerSeat = 0, outcome = (int)MatchOutcome.Running,
                attackTokenAvailable = false };
            token.Synchronize(snapshot, false);
            Assert(token.State == AttackTokenPresenter.PlaybackState.Staying,
                "spent token stays visible");
            token.HideImmediately();
            snapshot.viewerSeat = 1;
            token.Synchronize(snapshot, false);
            Assert(Get<Image>(token, "selfToken").enabled && !token.IsPlaying,
                "reconnect maps viewer without animation");

            // Shorter-than-token banner proves the join and input/readiness gate.
            Set(banner, "enterDuration", 0f);
            Set(banner, "holdDuration", 0f);
            Set(banner, "exitDuration", 0f);
            var stack = new Stack<IEnumerator>();
            stack.Push(banner.PlayRoundStart(3, 0, 1));
            bool sawExit = false;
            bool sawEntry = false;
            int ticks = 0;
            while (stack.Count > 0 && ticks++ < 400)
            {
                IEnumerator top = stack.Peek();
                if (!top.MoveNext())
                {
                    (stack.Pop() as IDisposable)?.Dispose();
                    continue;
                }
                if (top.Current is IEnumerator child)
                {
                    stack.Push(child);
                    continue;
                }
                if (token.IsPlaying)
                {
                    Assert(banner.IsPlaying, "readiness gate during token animation");
                    Assert(Get<GameObject>(banner, "gameplayInputBlocker").activeSelf,
                        "input gate during token animation");
                }
                if (token.State == AttackTokenPresenter.PlaybackState.Disappearing)
                {
                    sawExit = true;
                    Assert(token.VisibleOwner == 1, "exit retains old owner");
                }
                if (token.State == AttackTokenPresenter.PlaybackState.Appearing)
                {
                    sawEntry = true;
                    Assert(sawExit && !Get<Image>(token, "selfToken").enabled,
                        "entry follows complete exit");
                    Assert(Get<TMP_Text>(banner, "label").text == "Vòng 3",
                        "entry uses the new round banner");
                }
                Advance(token, 0.06f);
            }
            Assert(stack.Count == 0 && sawExit && sawEntry, "round sequence completes");
            Assert(!banner.IsPlaying && !token.IsPlaying, "readiness releases after both");
            snapshot.phase = (int)MatchPhase.Finished;
            token.Synchronize(snapshot, false);
            Assert(token.State == AttackTokenPresenter.PlaybackState.Hidden, "finished hides");
            Debug.Log($"ATTACK_TOKEN_VALIDATION_PASS: {checks} checks.");
            // Discard test-only changes; never serialize the shortened banner timings.
            EditorSceneManager.OpenScene("Assets/Scenes/GameScene.unity");
        }

        public static void InstallAndValidate()
        {
            AttackTokenInstaller.Install();
            Validate();
        }

        #region Helpers

        private static void Advance(AttackTokenPresenter token, float delta)
        {
            typeof(AttackTokenPresenter).GetMethod("Advance", Private)
                .Invoke(token, new object[] { delta });
        }

        private static T Get<T>(object target, string field)
        {
            return (T)target.GetType().GetField(field, Private).GetValue(target);
        }

        private static void Set(object target, string field, object value)
        {
            target.GetType().GetField(field, Private).SetValue(target, value);
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Attack token: " + message);
            checks++;
        }

        #endregion
    }
}
