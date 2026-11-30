using System;
using UniNet.Core;
using UniNet.Core.Hosting;
using UnityEngine;

namespace UniNet.Unity
{
    /// <summary>
    /// Network parent (hierarchy attachment) — server-authoritative parent/child links for replicated objects.
    /// The parent is described by its network identity (<see cref="NetworkBehaviour.NetId"/> + slot), never by a
    /// Transform reference, so a link survives scene transitions, respawns and late client registration: the child
    /// re-resolves the parent from the client object table every frame it is missing.
    /// The child's local pose is replicated as well, because a parented object's world pose is (parent pose × local pose)
    /// and only the server may decide where the child sits.
    /// Opt-in: nothing happens until the server calls <see cref="TrySetParent(NetworkBehaviour)"/> — an object without a
    /// link keeps its transform hierarchy untouched.
    /// </summary>
    /// <remarks>
    /// Promotion policy: the framework never re-parents a child on the server when its parent is destroyed. Unity destroys
    /// the whole child hierarchy with the parent, so "promotion" there would require the game to detach the children
    /// first (call <see cref="ClearParent"/> on them in its own destroy path). On clients the policy is the opposite and
    /// automatic: a child whose parent disappears is detached to the scene root with its world pose preserved, so a
    /// late-registered or already-destroyed parent can never leave a child stuck in a dead transform or hide it.
    /// </remarks>
    [DisallowMultipleComponent]
    public sealed partial class NetworkParent : NetworkBehaviour
    {
        /// <summary>
        /// Ancestor walk limit for cycle detection — deep hierarchies are legal, unbounded walks are not.
        /// A proposed parent deeper than this below the child is rejected as a (likely) cycle.
        /// </summary>
        public const int MaxParentDepth = 64;

        [Replicated(Notify = nameof(OnParentNetIdChanged))]
        private ulong _parentNetId;

        [Replicated(Notify = nameof(OnParentSubIdChanged))]
        private byte _parentSubId;

        // Local pose under the parent — replicated as plain floats (no notify: Update applies them, which keeps the
        // apply order independent of per-field callback order).
        [Replicated] private float _lpx;
        [Replicated] private float _lpy;
        [Replicated] private float _lpz;
        [Replicated] private float _lrx;
        [Replicated] private float _lry;
        [Replicated] private float _lrz;
        [Replicated] private float _lrw = 1f;

        private NetworkBehaviour _serverParent;    // authority-side link (the Transform is the truth on the server)
        private NetworkBehaviour _resolvedParent;  // client-side link, re-resolved from the object table
        private ulong _resolvedNetId;
        private byte _resolvedSubId;

        /// <summary>True while this object has a replicated parent link (server intent, even if not yet resolved here).</summary>
        public bool HasParent => _parentNetId != 0;

        /// <summary>
        /// The parent this object is attached to — the authority-side reference on the server, the resolved component on
        /// clients (null while the parent is not registered locally yet, or after it went away).
        /// </summary>
        public NetworkBehaviour CurrentParent => _serverParent != null ? _serverParent : _resolvedParent;

        /// <summary>Parent identity as replicated (0 = none) — the link that survives scene transitions.</summary>
        public ulong ParentNetId => _parentNetId;

        private void Awake()
        {
            // Cache the identity before any parenting can change a hierarchy-path fallback hash.
            _ = NetId;
            var r = transform.localRotation;
            _lrx = r.x;
            _lry = r.y;
            _lrz = r.z;
            _lrw = r.w;
        }

        /// <summary>F07 — pooled reuse skips Awake: drop the resolved links and re-seed the replicated local rotation (a zero
        /// quaternion from the generator reset is not a valid rotation). The parent identity itself is server state and stays
        /// unset until the new life's baseline arrives.</summary>
        protected override void OnNetworkPoolReset()
        {
            _serverParent = null;
            _resolvedParent = null;
            _resolvedNetId = 0;
            _resolvedSubId = 0;
            var r = transform.localRotation;
            _lrx = r.x;
            _lry = r.y;
            _lrz = r.z;
            _lrw = r.w;
        }

        /// <summary>
        /// Attaches this object to <paramref name="parent"/>, keeping its current world pose.
        /// Server-only. Rejects null, self, and any parent that is this object's descendant (cycle).
        /// </summary>
        public bool TrySetParent(NetworkBehaviour parent)
        {
            if (!IsServer || parent == null || parent == this) return false;
            if (parent.NetId == NetId && parent.SubId == SubId) return false;
            if (IsDescendantOfMe(parent.transform)) return false;

            _serverParent = parent;
            _parentNetId = parent.NetId;
            _parentSubId = parent.SubId;
            transform.SetParent(parent.transform, true);   // world pose stays, the local pose is derived below
            SampleLocalPose();
            return true;
        }

        /// <summary>Attaches this object to <paramref name="parent"/> at an explicit local pose. Server-only.</summary>
        public bool TrySetParent(NetworkBehaviour parent, Vector3 localPosition, Quaternion localRotation)
        {
            if (!TrySetParent(parent)) return false;
            transform.localPosition = localPosition;
            transform.localRotation = localRotation;
            SampleLocalPose();
            return true;
        }

        /// <summary>
        /// Detaches to the scene root, keeping the current world pose, and replicates the cleared link.
        /// Server-only — call it before destroying a parent if the children must survive.
        /// </summary>
        public void ClearParent()
        {
            if (!IsServer) return;
            _serverParent = null;
            _parentNetId = 0;
            _parentSubId = 0;
            if (transform.parent != null) transform.SetParent(null, true);
        }

        /// <summary>True when <paramref name="candidate"/> sits below this object — attaching to it would form a cycle.</summary>
        private bool IsDescendantOfMe(Transform candidate)
        {
            var t = candidate;
            for (int depth = 0; t != null && depth < MaxParentDepth; depth++, t = t.parent)
                if (t == transform) return true;
            return t != null;   // still not at this object after the cap: reject as a likely cycle instead of a half-applied link
        }

        private void SampleLocalPose()
        {
            var p = transform.localPosition;
            _lpx = p.x;
            _lpy = p.y;
            _lpz = p.z;
            var r = transform.localRotation;
            _lrx = r.x;
            _lry = r.y;
            _lrz = r.z;
            _lrw = r.w;
        }

        private void Update()
        {
            if (IsServer)
            {
                // A destroyed parent leaves a fake-null reference: promote the child instead of keeping a dead link.
                if (_parentNetId != 0 && _serverParent == null)
                {
                    ClearParent();
                    return;
                }
                if (_parentNetId != 0) SampleLocalPose();   // the authoritative local pose is the Transform's
                return;
            }
            if (IsClient) ApplyRemote();
        }

        private void ApplyRemote()
        {
            if (_parentNetId == 0)
            {
                if (transform.parent != null) transform.SetParent(null, true);   // promotion: keep the world pose
                _resolvedParent = null;
                return;
            }

            if (_resolvedParent == null) ResolveParent();
            if (_resolvedParent == null) return;   // parent not registered here (yet) — retry next frame, stay put

            var target = _resolvedParent.transform;
            if (transform.parent != target) transform.SetParent(target, true);
            transform.localPosition = new Vector3(_lpx, _lpy, _lpz);
            transform.localRotation = new Quaternion(_lrx, _lry, _lrz, _lrw);
        }

        private void ResolveParent()
        {
            _resolvedNetId = _parentNetId;
            _resolvedSubId = _parentSubId;
            _resolvedParent = UniNetEnvironment.Client?.Get(_parentNetId, _parentSubId) as NetworkBehaviour;
        }

        private void OnParentNetIdChanged(ulong previous)
        {
            _resolvedParent = null;   // re-resolve from the new identity
            _resolvedNetId = 0;
        }

        private void OnParentSubIdChanged(byte previous)
        {
            _resolvedParent = null;
            _resolvedNetId = 0;
        }
    }
}
