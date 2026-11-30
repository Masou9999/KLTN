using System.Collections;
using KLTN.Audio;
using KLTN.Game.Domain;
using KLTN.Game.Networking;
using UnityEngine;
using UnityEngine.UI;

namespace KLTN.Game.Presentation
{
    /// <summary>
    /// Presents the authoritative round owner at the viewer-relative board positions.
    /// Round banners own transition timing; snapshots only reconcile stable state.
    /// </summary>
    public sealed class AttackTokenPresenter : MonoBehaviour
    {
        #region Configuration

        private const int FrameCount = 24;
        private const float FrameSeconds = 0.06f;
        // Zero-based: appear frames 7–18, disappear frames 13–24.
        private const int AppearSoundFrame = 6;
        private const int DisappearSoundFrame = 12;

        public enum PlaybackState { Hidden, Appearing, Staying, Disappearing }

        #endregion

        #region Serialized Fields

        [SerializeField] private Image selfToken;
        [SerializeField] private Image opponentToken;
        [SerializeField] private Sprite[] appearFrames;
        [SerializeField] private Sprite[] stayingFrames;
        [SerializeField] private Sprite[] disappearFrames;
        [SerializeField] private AudioSource sfxSource;
        [SerializeField] private AudioClip appearSound;
        [SerializeField] private AudioClip disappearSound;

        #endregion

        #region Runtime State

        private Image visibleToken;
        private double elapsed;
        private bool soundPlayed;
        private int viewerSeat = -1;

        public PlaybackState State { get; private set; }
        public int PresentedRound { get; private set; }
        public int VisibleOwner { get; private set; } = -1;
        public int CurrentFrame { get; private set; }
        public bool IsPlaying => State == PlaybackState.Appearing
            || State == PlaybackState.Disappearing;

        #endregion

        #region Unity Lifecycle

        private void Awake()
        {
            MatchSorting.Apply(GetComponent<Canvas>(), MatchSorting.Hud);
        }

        private void OnEnable()
        {
            AudioVolumeSettings.Changed += ApplyVolume;
            ApplyVolume();
        }

        private void Update()
        {
            Advance(Time.unscaledDeltaTime);
        }

        private void OnDisable()
        {
            AudioVolumeSettings.Changed -= ApplyVolume;
            HideImmediately();
        }

        #endregion

        #region Public API

        /// <summary>
        /// Restores reconnects without sound. First-round appearance is deferred to
        /// its banner, independent of snapshot subscriber ordering.
        /// </summary>
        public void Synchronize(MatchSnapshotDto snapshot, bool deferFirstRound)
        {
            if (snapshot == null || snapshot.roundNumber < 1
                || snapshot.phase == (int)MatchPhase.Finished
                || snapshot.outcome != (int)MatchOutcome.Running)
            {
                HideImmediately();
                return;
            }

            if (deferFirstRound || IsPlaying)
            {
                return;
            }

            if (PresentedRound == snapshot.roundNumber
                && VisibleOwner == snapshot.attackTokenOwner
                && viewerSeat == snapshot.viewerSeat && State == PlaybackState.Staying)
            {
                return;
            }

            SelectOwner(snapshot.roundNumber, snapshot.attackTokenOwner,
                snapshot.viewerSeat);
            SetState(PlaybackState.Staying);
        }

        /// <summary>Finishes the old owner's exit before the next round is shown.</summary>
        public IEnumerator DisappearBeforeRound(int nextRound)
        {
            if (!isActiveAndEnabled || nextRound <= PresentedRound || visibleToken == null
                || State == PlaybackState.Hidden)
            {
                yield break;
            }

            SetState(PlaybackState.Disappearing);
            while (State == PlaybackState.Disappearing)
            {
                yield return null;
            }
        }

        /// <summary>Starts once, at the same presentation boundary as the banner.</summary>
        public void BeginRound(int round, int owner, int viewer)
        {
            if (!isActiveAndEnabled || round <= PresentedRound)
            {
                return;
            }

            SelectOwner(round, owner, viewer);
            SetState(PlaybackState.Appearing);
        }

        public void HideImmediately()
        {
            if (selfToken != null) selfToken.enabled = false;
            if (opponentToken != null) opponentToken.enabled = false;
            if (sfxSource != null) sfxSource.Stop();
            visibleToken = null;
            PresentedRound = 0;
            VisibleOwner = -1;
            viewerSeat = -1;
            SetState(PlaybackState.Hidden);
        }

        #endregion

        #region Playback

        private void SelectOwner(int round, int owner, int viewer)
        {
            selfToken.enabled = false;
            opponentToken.enabled = false;
            PresentedRound = round;
            VisibleOwner = owner;
            viewerSeat = viewer;
            visibleToken = owner == viewer ? selfToken : opponentToken;
            visibleToken.enabled = true;
        }

        private void SetState(PlaybackState state)
        {
            State = state;
            elapsed = 0f;
            CurrentFrame = 0;
            soundPlayed = false;
            ApplyFrame();
        }

        private void Advance(float deltaTime)
        {
            if (State == PlaybackState.Hidden || visibleToken == null) return;

            elapsed += deltaTime;
            int frame = (int)(elapsed / FrameSeconds);
            CurrentFrame = State == PlaybackState.Staying
                ? frame % FrameCount : Mathf.Min(frame, FrameCount - 1);
            ApplyFrame();

            int cue = State == PlaybackState.Appearing ? AppearSoundFrame
                : State == PlaybackState.Disappearing ? DisappearSoundFrame : -1;
            if (cue >= 0 && !soundPlayed && CurrentFrame >= cue)
            {
                soundPlayed = true;
                AudioClip clip = State == PlaybackState.Appearing
                    ? appearSound : disappearSound;
                if (sfxSource != null && clip != null) sfxSource.PlayOneShot(clip);
            }

            if (frame < FrameCount) return;
            if (State == PlaybackState.Appearing)
            {
                SetState(PlaybackState.Staying);
            }
            else if (State == PlaybackState.Disappearing)
            {
                visibleToken.enabled = false;
                SetState(PlaybackState.Hidden);
            }
            else
            {
                elapsed %= FrameCount * FrameSeconds;
            }
        }

        private void ApplyFrame()
        {
            Sprite[] frames = State == PlaybackState.Appearing ? appearFrames
                : State == PlaybackState.Disappearing ? disappearFrames : stayingFrames;
            if (visibleToken != null && frames != null && frames.Length == FrameCount)
            {
                visibleToken.sprite = frames[CurrentFrame];
            }
        }

        private void ApplyVolume()
        {
            if (sfxSource == null) return;
            sfxSource.volume = AudioVolumeSettings.SfxVolume;
            sfxSource.mute = AudioVolumeSettings.SfxMuted;
        }

        #endregion
    }
}
