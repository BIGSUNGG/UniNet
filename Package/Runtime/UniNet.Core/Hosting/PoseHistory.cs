using System;

namespace UniNet.Core.Hosting
{
    /// <summary>
    /// F03 — server-side pose history for hitbox rewind. Records a full pose (position + rotation) on the
    /// server time axis and samples it at a past timestamp. Positions interpolate linearly and rotations
    /// slerp between adjacent samples; both hold the nearest end value outside the recorded range. The
    /// rotation is what makes a rotated hitbox (a child collider or a shaped volume) judge at its historical
    /// orientation instead of only its historical position.
    /// </summary>
    public sealed class PoseHistory
    {
        private readonly (double Time, float X, float Y, float Z, float Rx, float Ry, float Rz, float Rw)[] _ring;
        private readonly double _minInterval;
        private int _head;    // next write slot
        private int _count;

        /// <summary>
        /// capacity is the sample retention limit (≥ 2); minSampleInterval is the minimum gap between records in
        /// seconds (0 = accept every record). With a gap, the window (capacity × interval) stays guaranteed
        /// regardless of frame rate.
        /// </summary>
        public PoseHistory(int capacity = 64, double minSampleInterval = 1.0 / 60.0)
        {
            if (capacity < 2) throw new ArgumentOutOfRangeException(nameof(capacity), "포즈 히스토리는 최소 2 샘플이 필요하다");
            _ring = new (double, float, float, float, float, float, float, float)[capacity];
            _minInterval = Math.Max(0.0, minSampleInterval);
        }

        /// <summary>Number of retained samples.</summary>
        public int SampleCount => _count;

        /// <summary>Records a pose on the server tick — discards time reversals, duplicates, and samples under the minimum gap, preserving the monotonic time axis and the window guarantee.</summary>
        public void Record(double time, float x, float y, float z, float rx, float ry, float rz, float rw)
        {
            if (_count > 0)
            {
                ref var last = ref _ring[(_head - 1 + _ring.Length) % _ring.Length];
                if (time <= last.Time) return;   // reversed or duplicate — discard
                if (time - last.Time < _minInterval) return;   // under minimum gap — discard (window guarantee)
            }
            _ring[_head] = (time, x, y, z, rx, ry, rz, rw);
            _head = (_head + 1) % _ring.Length;
            _count = Math.Min(_count + 1, _ring.Length);
        }

        /// <summary>
        /// Queries a past pose — position lerp and rotation slerp between adjacent samples, nearest end-value
        /// hold outside the history range. Returns false when empty (rewind unavailable — the caller falls
        /// back to the current pose).
        /// </summary>
        public bool Sample(double time, out float x, out float y, out float z,
                           out float rx, out float ry, out float rz, out float rw)
        {
            if (_count == 0)
            {
                x = y = z = 0f;
                rx = ry = rz = 0f;
                rw = 1f;
                return false;
            }

            ref var latest = ref _ring[(_head - 1 + _ring.Length) % _ring.Length];
            if (_count == 1 || !(time <= latest.Time))
            {
                x = latest.X; y = latest.Y; z = latest.Z;
                rx = latest.Rx; ry = latest.Ry; rz = latest.Rz; rw = latest.Rw;
                return true;
            }

            int oldest = (_head - _count + _ring.Length) % _ring.Length;
            // Record keeps the time axis strictly ascending — binary search for the first sample at or after time.
            int lo = 1, hi = _count - 1;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (time <= _ring[(oldest + mid) % _ring.Length].Time) hi = mid;
                else lo = mid + 1;
            }
            var a = _ring[(oldest + lo - 1) % _ring.Length];
            var b = _ring[(oldest + lo) % _ring.Length];
            double span = b.Time - a.Time;
            double alpha = span > 0 ? Math.Min(1.0, Math.Max(0.0, (time - a.Time) / span)) : 1.0;
            x = (float)(a.X + (b.X - a.X) * alpha);
            y = (float)(a.Y + (b.Y - a.Y) * alpha);
            z = (float)(a.Z + (b.Z - a.Z) * alpha);

            // Slerp with shortest-arc selection and a nlerp fallback for near-parallel samples (avoids a
            // division by a vanishing sin(theta)). Normalizing the result keeps the caller's rotation valid.
            double ax = a.Rx, ay = a.Ry, az = a.Rz, aw = a.Rw;
            double bx = b.Rx, by = b.Ry, bz = b.Rz, bw = b.Rw;
            double dot = ax * bx + ay * by + az * bz + aw * bw;
            if (dot < 0.0)
            {
                bx = -bx; by = -by; bz = -bz; bw = -bw;
                dot = -dot;
            }
            double wa, wb;
            if (dot > 0.9995)
            {
                wa = 1.0 - alpha;
                wb = alpha;
            }
            else
            {
                double theta = Math.Acos(Math.Min(1.0, dot));
                double sinTheta = Math.Sin(theta);
                wa = Math.Sin((1.0 - alpha) * theta) / sinTheta;
                wb = Math.Sin(alpha * theta) / sinTheta;
            }
            double qx = ax * wa + bx * wb;
            double qy = ay * wa + by * wb;
            double qz = az * wa + bz * wb;
            double qw = aw * wa + bw * wb;
            double lenSq = qx * qx + qy * qy + qz * qz + qw * qw;
            if (lenSq < 1e-12)
            {
                rx = ry = rz = 0f;
                rw = 1f;
                return true;
            }
            double inv = 1.0 / Math.Sqrt(lenSq);
            rx = (float)(qx * inv);
            ry = (float)(qy * inv);
            rz = (float)(qz * inv);
            rw = (float)(qw * inv);
            return true;
        }

        /// <summary>Oldest retained sample time (false when empty).</summary>
        public bool TryGetOldestTime(out double time)
        {
            if (_count == 0) { time = 0; return false; }
            time = _ring[(_head - _count + _ring.Length) % _ring.Length].Time;
            return true;
        }

        /// <summary>Latest retained sample time (false when empty).</summary>
        public bool TryGetLatestTime(out double time)
        {
            if (_count == 0) { time = 0; return false; }
            time = _ring[(_head - 1 + _ring.Length) % _ring.Length].Time;
            return true;
        }

        /// <summary>Drops every sample (pool reuse / despawn).</summary>
        public void Clear()
        {
            _head = 0;
            _count = 0;
        }
    }
}
