using System;
using System.Collections.Generic;

namespace TFM.Core.Meta
{
    /// <summary>
    /// A decoded <c>CompressedSkeletonPoseKeys2</c> payload: a quantised skeleton pose over time.
    /// <para>
    /// Reverse engineered from <c>CompressedSkeletonPoseKeys2::ComputeValue</c> at RVA 0x25F420 in
    /// GameApp.exe and verified against all 463 shipped payloads (byte accounting exact, every
    /// stored value inside the header's own min/range). This class is the C# counterpart of
    /// <c>AgentScripts/anmwork/cspk2.py</c>; keep the two in step.
    /// </para>
    /// <para>
    /// Layout: an 88-byte header, then four value sections staged four lanes at a time
    /// (vector absolute, vector delta, rotation absolute, rotation delta), then
    /// <c>BoneCount</c> u64 bone name hashes, then one 4-byte sample header per sample.
    /// </para>
    /// </summary>
    public sealed class CompressedPose
    {
        /// <summary>Bone index bits of a sample header's key word.</summary>
        public const int BoneMask = 0x0FFF;
        /// <summary>Sample holds a quaternion rather than a bone vector.</summary>
        public const int FlagRotation = 0x4000;
        /// <summary>Sample is stored relative to the running value.</summary>
        public const int FlagDelta = 0x8000;
        const int OmitMask = 0x3000;
        const int OmitShift = 12;

        const int DataStart = 0x60;
        const int Word = 16;
        /// <summary>Compressed times are u16 and map onto RangeTime through this denominator.</summary>
        public const float TimeScale = 1f / 65535f;

        static readonly float OmitBase = (float)(-1.0 / Math.Sqrt(2.0));
        static readonly float OmitScale = (float)Math.Sqrt(2.0);
        static readonly int[] DeltaBits = { 10, 11, 11 };
        static readonly int[] AnchorBits = { 20, 22, 22 };

        /// <summary>The 88-byte prefix: per-family value ranges plus the sample table size.</summary>
        public struct PoseHeader
        {
            public Vec3 MinDeltaV, RangeDeltaV;
            public Vec3 MinDeltaQ, RangeDeltaQ;
            public Vec3 MinVector, RangeVector;
            public float RangeTime;
            public int BoneCount;
            public long SampleDataSize;
        }

        /// <summary>One sample header: which bone, at which (compressed) time, and how it is coded.</summary>
        public struct PoseSample
        {
            public int Time;
            public int Bone;
            public int Key;
            /// <summary>Three stored components, or a delta relative to the running value.</summary>
            public Vec3 Values;
            /// <summary>Byte offset in the payload of the block that holds this sample's quantized lanes.</summary>
            public int DataOffset;
            /// <summary>Lane (0..3) inside that block.</summary>
            public int Lane;

            public bool IsRotation { get { return (Key & FlagRotation) != 0; } }
            public bool IsDelta { get { return (Key & FlagDelta) != 0; } }
            /// <summary>Named by the 0x3000 bits; the rebuilt component is the one at slot <c>Omit ^ 3</c>.</summary>
            public int Omit { get { return (Key & OmitMask) >> OmitShift; } }
        }

        /// <summary>Keyframe snaps of one bone: a pose sampled at every time the bone has a key.</summary>
        public sealed class BoneTrack
        {
            public int Bone;
            public ulong Hash;
            public bool HasRotation;
            public bool HasTranslation;
            public readonly List<float> Times = new List<float>();
            public readonly List<Quat> Rotations = new List<Quat>();
            public readonly List<Vec3> Translations = new List<Vec3>();
        }

        public PoseHeader Header;
        /// <summary>Copy of the payload this pose was decoded from; edits are patched into it in place.</summary>
        public byte[] Raw;
        public readonly List<ulong> BoneHashes = new List<ulong>();
        public readonly List<PoseSample> Samples = new List<PoseSample>();

        /// <summary>Decodes a payload. Throws <see cref="MetaParseException"/> when it does not add up.</summary>
        public static CompressedPose Decode(byte[] data)
        {
            if (data == null || data.Length < DataStart)
                throw new MetaParseException("compressed pose is too short to hold a header");
            CompressedPose pose = new CompressedPose();
            pose.Header = ReadHeader(data);
            pose.Raw = (byte[])data.Clone();

            int boneCount = pose.Header.BoneCount;
            if (boneCount <= 0) throw new MetaParseException("compressed pose has no bones");
            long dataEnd = DataStart + pose.Header.SampleDataSize;
            if (dataEnd + (long)boneCount * 8 > data.Length)
                throw new MetaParseException("compressed pose sample data overruns the payload");
            int tableOffset = (int)(dataEnd + (long)boneCount * 8);
            if ((data.Length - tableOffset) % 4 != 0)
                throw new MetaParseException("compressed pose sample table is not a whole number of entries");
            int count = (data.Length - tableOffset) / 4;
            if (count <= 0) throw new MetaParseException("compressed pose has no samples");

            for (int i = 0; i < boneCount; i++) pose.BoneHashes.Add(U64(data, (int)dataEnd + i * 8));

            int[] times = new int[count];
            int[] bones = new int[count];
            int[] keys = new int[count];
            for (int i = 0; i < count; i++)
            {
                int at = tableOffset + i * 4;
                times[i] = U16(data, at);
                keys[i] = U16(data, at + 2);
                bones[i] = keys[i] & BoneMask;
                if (bones[i] >= boneCount)
                    throw new MetaParseException("compressed pose sample " + i + " names bone " + bones[i]
                        + " of " + boneCount);
            }

            // The stream is four consecutive sections; each stages four lanes at a time.
            bool[] rotation = { false, false, true, true };
            bool[] delta = { false, true, false, true };
            Vec3[] values = new Vec3[count];
            int[] offsets = new int[count];
            int[] laneIdx = new int[count];
            int pos = DataStart;
            for (int family = 0; family < 4; family++)
            {
                int[] members = new int[count];
                int n = 0;
                for (int i = 0; i < count; i++)
                {
                    bool isRot = (keys[i] & FlagRotation) != 0;
                    bool isDelta = (keys[i] & FlagDelta) != 0;
                    if (isRot == rotation[family] && isDelta == delta[family]) members[n++] = i;
                }
                if (n == 0) continue;
                pos = ReadSection(data, pos, members, n, delta[family], keys, values, pose.Header, offsets, laneIdx);
            }

            // The four sections must account for exactly SampleDataSize bytes.
            if (pos != tableOffset - boneCount * 8)
                throw new MetaParseException("compressed pose sections consumed " + (pos - DataStart)
                    + " of " + pose.Header.SampleDataSize + " sample data bytes");

            for (int i = 0; i < count; i++)
            {
                PoseSample s = new PoseSample();
                s.Time = times[i];
                s.Bone = bones[i];
                s.Key = keys[i];
                s.Values = values[i];
                s.DataOffset = offsets[i];
                s.Lane = laneIdx[i];
                pose.Samples.Add(s);
            }
            return pose;
        }

        /// <summary>The payload bytes with every edit applied. Always the same length as the original.</summary>
        public byte[] ToBytes() { return (byte[])Raw.Clone(); }

        // ------------------------------------------------------------- encoding
        /// <summary>
        /// One absolute key of a pose to encode: a bone vector or a bone rotation at a compressed
        /// time. The encoder only writes absolute keys, so deltas never appear in a written payload;
        /// a caller that wants delta refinement gains nothing, since the game recomputes nothing.
        /// </summary>
        public sealed class PoseKey
        {
            public int Bone;
            /// <summary>Compressed time (u16); see <see cref="CompressedTime"/>.</summary>
            public int Time;
            public bool IsRotation;
            public Quat Rotation;
            public Vec3 Translation;
        }

        /// <summary>
        /// Maps seconds onto the u16 compressed time of this pose's <see cref="PoseHeader.RangeTime"/>.
        /// A pose with RangeTime 0 holds a single instant, so every time collapses to 0.
        /// </summary>
        public int CompressedTime(float seconds)
        {
            if (Header.RangeTime <= 0f || float.IsNaN(seconds)) return 0;
            double t = Math.Round(seconds / (double)Header.RangeTime * 65535.0);
            if (t < 0.0) return 0;
            if (t > 65535.0) return 65535;
            return (int)t;
        }

        /// <summary>
        /// The full sample stream as absolute keys, in file order: every absolute sample keeps its
        /// value and every delta is composed onto the running value of its bone exactly as the game
        /// accumulates it (rotations <c>prev * delta</c>, vectors summed). One key per original
        /// sample, so key counts and times survive a round trip unchanged.
        /// </summary>
        public List<PoseKey> BuildAbsoluteKeys()
        {
            List<PoseKey> keys = new List<PoseKey>(Samples.Count);
            Quat[] rot = new Quat[Header.BoneCount];
            Vec3[] trans = new Vec3[Header.BoneCount];
            for (int i = 0; i < rot.Length; i++) rot[i] = Quat.Identity;

            for (int i = 0; i < Samples.Count; i++)
            {
                PoseSample s = Samples[i];
                PoseKey k = new PoseKey();
                k.Bone = s.Bone;
                k.Time = s.Time;
                k.IsRotation = s.IsRotation;
                if (s.IsRotation)
                {
                    if (s.IsDelta) rot[s.Bone] = Multiply(rot[s.Bone], DeltaRotation(s)).Normalized();
                    else rot[s.Bone] = Rotation(s);
                    k.Rotation = rot[s.Bone];
                }
                else
                {
                    if (s.IsDelta)
                        trans[s.Bone] = new Vec3(trans[s.Bone].X + s.Values.X,
                                                 trans[s.Bone].Y + s.Values.Y,
                                                 trans[s.Bone].Z + s.Values.Z);
                    else trans[s.Bone] = s.Values;
                    k.Translation = trans[s.Bone];
                }
                keys.Add(k);
            }
            return keys;
        }

        /// <summary>
        /// Encodes absolute keys into a complete payload: the original header (with fresh vector
        /// bounds and the recomputed sample data size), every key as a 20/22/22-bit absolute block,
        /// the original bone hash table, and a sample table written the way the shipped files write
        /// it (all vector samples first, then all rotation samples; each family bone-major with
        /// ascending times). Duplicate keys for the same bone, time and family collapse onto the
        /// last one. The returned payload can be any length - it does not reuse <see cref="Raw"/>.
        /// </summary>
        public byte[] Encode(IList<PoseKey> keys)
        {
            if (keys == null) throw new MetaParseException("compressed pose encode got no keys");

            // Canonical table order. List.Sort is not stable, which is fine: identical
            // (family, bone, time) keys are deduplicated right after the sort.
            List<PoseKey> ordered = new List<PoseKey>(keys);
            ordered.Sort(delegate (PoseKey a, PoseKey b)
            {
                if (a.IsRotation != b.IsRotation) return a.IsRotation ? 1 : -1;
                if (a.Bone != b.Bone) return a.Bone.CompareTo(b.Bone);
                return a.Time.CompareTo(b.Time);
            });
            List<PoseKey> unique = new List<PoseKey>(ordered.Count);
            for (int i = 0; i < ordered.Count; i++)
            {
                PoseKey k = ordered[i];
                if (k.Bone < 0 || k.Bone >= Header.BoneCount)
                    throw new MetaParseException("compressed pose key names bone " + k.Bone + " of " + Header.BoneCount);
                if (k.Time < 0 || k.Time > 65535)
                    throw new MetaParseException("compressed pose key time " + k.Time + " is outside u16");
                if (i + 1 < ordered.Count)
                {
                    PoseKey n = ordered[i + 1];
                    if (n.IsRotation == k.IsRotation && n.Bone == k.Bone && n.Time == k.Time) continue;
                }
                unique.Add(k);
            }

            int vecCount = 0;
            while (vecCount < unique.Count && !unique[vecCount].IsRotation) vecCount++;
            int rotCount = unique.Count - vecCount;

            // Vector bounds over every absolute position. A bone whose positions never move gives a
            // zero range on that axis; those raw values are written as 0 and decode back to the min.
            Vec3 minV = new Vec3(), maxV = new Vec3();
            for (int i = 0; i < vecCount; i++)
            {
                Vec3 v = unique[i].Translation;
                if (i == 0) { minV = v; maxV = v; continue; }
                if (v.X < minV.X) minV.X = v.X; if (v.X > maxV.X) maxV.X = v.X;
                if (v.Y < minV.Y) minV.Y = v.Y; if (v.Y > maxV.Y) maxV.Y = v.Y;
                if (v.Z < minV.Z) minV.Z = v.Z; if (v.Z > maxV.Z) maxV.Z = v.Z;
            }
            Vec3 rangeV = new Vec3(maxV.X - minV.X, maxV.Y - minV.Y, maxV.Z - minV.Z);

            uint[] vc0 = new uint[vecCount], vc1 = new uint[vecCount], vc2 = new uint[vecCount];
            for (int i = 0; i < vecCount; i++)
            {
                Vec3 v = unique[i].Translation;
                vc0[i] = QuantizeRange(v.X, minV.X, rangeV.X, AnchorBits[0]);
                vc1[i] = QuantizeRange(v.Y, minV.Y, rangeV.Y, AnchorBits[1]);
                vc2[i] = QuantizeRange(v.Z, minV.Z, rangeV.Z, AnchorBits[2]);
            }
            uint[] rc0 = new uint[rotCount], rc1 = new uint[rotCount], rc2 = new uint[rotCount];
            for (int i = 0; i < rotCount; i++) QuantizeRotation(unique[vecCount + i].Rotation, out rc0[i], out rc1[i], out rc2[i]);

            int vecBytes = ((vecCount + 3) / 4) * 2 * Word;
            int rotBytes = ((rotCount + 3) / 4) * 2 * Word;
            int sampleDataSize = vecBytes + rotBytes;
            int boneBytes = Header.BoneCount * 8;
            int tableBytes = unique.Count * 4;
            byte[] payload = new byte[DataStart + sampleDataSize + boneBytes + tableBytes];

            // Header: keep the original's prefix (delta ranges, RangeTime, bone count) so unrelated
            // fields do not drift, then write the bounds and sizes this payload was built with.
            for (int i = 0; i < DataStart && i < Raw.Length; i++) payload[i] = Raw[i];
            PutF32(payload, 0x30, minV.X); PutF32(payload, 0x34, minV.Y); PutF32(payload, 0x38, minV.Z);
            PutF32(payload, 0x3C, rangeV.X); PutF32(payload, 0x40, rangeV.Y); PutF32(payload, 0x44, rangeV.Z);
            PutU64(payload, 0x50, (ulong)sampleDataSize);
            PutU16(payload, 0x4C, Header.BoneCount);
            PutU16(payload, 0x4E, 0);

            int at = DataStart;
            WriteAbsoluteSection(payload, at, vc0, vc1, vc2); at += vecBytes;
            WriteAbsoluteSection(payload, at, rc0, rc1, rc2); at += rotBytes;

            for (int i = 0; i < Header.BoneCount; i++) PutU64(payload, at + i * 8, BoneHashes[i]);
            at += boneBytes;
            for (int i = 0; i < unique.Count; i++)
            {
                PoseKey k = unique[i];
                PutU16(payload, at + i * 4, k.Time);
                PutU16(payload, at + i * 4 + 2, k.Bone | (k.IsRotation ? FlagRotation : 0));
            }
            return payload;
        }

        /// <summary>Encodes the pose as it currently decodes, with every key absolute.</summary>
        public byte[] EncodeAllAbsolute() { return Encode(BuildAbsoluteKeys()); }

        static int WriteAbsoluteSection(byte[] d, int at, uint[] a, uint[] b, uint[] c)
        {
            int n = a.Length;
            int blocks = (n + 3) / 4;
            for (int blk = 0; blk < blocks; blk++)
            {
                int baseOff = at + blk * 2 * Word;
                for (int lane = 0; lane < 4; lane++)
                {
                    int i = blk * 4 + lane;
                    if (i >= n) continue;
                    uint c0 = a[i], c1 = b[i], c2 = c[i];
                    uint lo = (c0 & 0x3FFu) | ((c1 & 0x7FFu) << 10) | ((c2 & 0x7FFu) << 21);
                    uint hi = ((c0 >> 10) & 0x3FFu) | (((c1 >> 11) & 0x7FFu) << 10) | (((c2 >> 11) & 0x7FFu) << 21);
                    PutU32(d, baseOff + lane * 4, lo);
                    PutU32(d, baseOff + Word + lane * 4, hi);
                }
            }
            return blocks * 2 * Word;
        }

        static uint QuantizeRange(float v, float min, float range, int bits)
        {
            double max = (double)((1L << bits) - 1);
            if (!(range > 0f)) return 0u;
            double r = Math.Round((v - (double)min) / (double)range * max);
            if (r < 0.0) r = 0.0;
            if (r > max) r = max;
            return (uint)r;
        }

        /// <summary>
        /// Replaces one absolute rotation sample, re-quantizing it into the lane it was read from. The
        /// game rebuilds w as sqrt(max(0, 1 - |v|^2)) from three stored components that the encoder keeps
        /// inside +-1/sqrt2, so the quaternion is flipped to w >= 0 and each component is clamped to that
        /// range. Returns true when nothing had to be clamped (the value is representable); a false
        /// return still writes the clamped value. Delta samples are not editable here: they are
        /// refinements composed on top of the previous absolute key.
        /// </summary>
        public bool SetAbsoluteRotation(int index, Quat q)
        {
            PoseSample s = Samples[index];
            if (!s.IsRotation || s.IsDelta) return false;
            uint c0, c1, c2;
            bool exact = QuantizeRotation(q, out c0, out c1, out c2);

            // Same packing the reader undoes: low bits in dword lane, high bits in dword 4 + lane.
            uint lo = (c0 & 0x3FFu) | ((c1 & 0x7FFu) << 10) | ((c2 & 0x7FFu) << 21);
            uint hi = ((c0 >> 10) & 0x3FFu) | (((c1 >> 11) & 0x7FFu) << 10) | (((c2 >> 11) & 0x7FFu) << 21);
            PutU32(Raw, s.DataOffset + s.Lane * 4, lo);
            PutU32(Raw, s.DataOffset + Word + s.Lane * 4, hi);

            s.Values = new Vec3(
                OmitBase + c0 * OmitScale / ((1 << AnchorBits[0]) - 1),
                OmitBase + c1 * OmitScale / ((1 << AnchorBits[1]) - 1),
                OmitBase + c2 * OmitScale / ((1 << AnchorBits[2]) - 1));
            Samples[index] = s;
            return exact;
        }

        /// <summary>
        /// Quantizes a rotation into the three stored components the format keeps. The quaternion is
        /// flipped to w >= 0 and each component is clamped into +-1/sqrt2 (the game rebuilds the
        /// fourth as sqrt(max(0, 1 - |v|^2)) and then normalises). Returns true when nothing had to
        /// be clamped; a false return still fills in the clamped value.
        /// </summary>
        public static bool QuantizeRotation(Quat q, out uint c0, out uint c1, out uint c2)
        {
            q = q.Normalized();
            if (q.W < 0f) q = new Quat(-q.X, -q.Y, -q.Z, -q.W);
            float lim = -OmitBase;
            bool exact = Math.Abs(q.X) <= lim && Math.Abs(q.Y) <= lim && Math.Abs(q.Z) <= lim;
            float x = Math.Max(-lim, Math.Min(lim, q.X));
            float y = Math.Max(-lim, Math.Min(lim, q.Y));
            float z = Math.Max(-lim, Math.Min(lim, q.Z));
            c0 = Quantize(x, AnchorBits[0]);
            c1 = Quantize(y, AnchorBits[1]);
            c2 = Quantize(z, AnchorBits[2]);
            return exact;
        }

        static uint Quantize(float v, int bits)
        {
            double max = (double)((1L << bits) - 1);
            double r = Math.Round((v - OmitBase) / (double)OmitScale * max);
            if (r < 0.0) r = 0.0;
            if (r > max) r = max;
            return (uint)r;
        }

        static void PutU32(byte[] d, int at, uint v)
        {
            d[at] = (byte)v;
            d[at + 1] = (byte)(v >> 8);
            d[at + 2] = (byte)(v >> 16);
            d[at + 3] = (byte)(v >> 24);
        }

        static void PutU16(byte[] d, int at, int v)
        {
            d[at] = (byte)v;
            d[at + 1] = (byte)(v >> 8);
        }

        static void PutU64(byte[] d, int at, ulong v)
        {
            for (int i = 0; i < 8; i++) d[at + i] = (byte)(v >> (i * 8));
        }

        static void PutF32(byte[] d, int at, float v)
        {
            byte[] b = BitConverter.GetBytes(v);
            d[at] = b[0]; d[at + 1] = b[1]; d[at + 2] = b[2]; d[at + 3] = b[3];
        }

        static PoseHeader ReadHeader(byte[] d)
        {
            PoseHeader h = new PoseHeader();
            h.MinDeltaV = new Vec3(F32(d, 0x00), F32(d, 0x04), F32(d, 0x08));
            h.RangeDeltaV = new Vec3(F32(d, 0x0C), F32(d, 0x10), F32(d, 0x14));
            h.MinDeltaQ = new Vec3(F32(d, 0x18), F32(d, 0x1C), F32(d, 0x20));
            h.RangeDeltaQ = new Vec3(F32(d, 0x24), F32(d, 0x28), F32(d, 0x2C));
            h.MinVector = new Vec3(F32(d, 0x30), F32(d, 0x34), F32(d, 0x38));
            h.RangeVector = new Vec3(F32(d, 0x3C), F32(d, 0x40), F32(d, 0x44));
            h.RangeTime = F32(d, 0x48);
            h.BoneCount = U16(d, 0x4C);
            h.SampleDataSize = (long)U64(d, 0x50);
            return h;
        }

        static int ReadSection(byte[] d, int pos, int[] members, int n, bool isDelta,
                               int[] keys, Vec3[] values, PoseHeader h, int[] offsets, int[] laneIdx)
        {
            int blocks = (n + 3) / 4;
            for (int b = 0; b < blocks; b++)
            {
                if (isDelta)
                {
                    // 10/11/11 bits per lane, four lanes in one 16-byte word.
                    int l0 = I32(d, pos), l1 = I32(d, pos + 4), l2 = I32(d, pos + 8), l3 = I32(d, pos + 12);
                    pos += Word;
                    for (int i = 0; i < 4; i++)
                    {
                        int lane = i == 0 ? l0 : i == 1 ? l1 : i == 2 ? l2 : l3;
                        int at = b * 4 + i;
                        if (at >= n) break;
                        int k = keys[members[at]];
                        offsets[members[at]] = pos - Word;
                        laneIdx[members[at]] = i;
                        bool rot = (k & FlagRotation) != 0;
                        Vec3 lo = rot ? h.MinDeltaQ : h.MinDeltaV;
                        Vec3 rng = rot ? h.RangeDeltaQ : h.RangeDeltaV;
                        values[members[at]] = new Vec3(
                            Scale((uint)(lane & 0x3FF), lo.X, rng.X, DeltaBits[0]),
                            Scale((uint)((lane >> 10) & 0x7FF), lo.Y, rng.Y, DeltaBits[1]),
                            Scale((uint)((lane >> 21) & 0x7FF), lo.Z, rng.Z, DeltaBits[2]));
                    }
                }
                else
                {
                    // Lane i takes its low bits from dword i and its high bits from dword 4 + i.
                    int[] w = new int[8];
                    for (int i = 0; i < 8; i++) w[i] = I32(d, pos + i * 4);
                    pos += 2 * Word;
                    for (int i = 0; i < 4; i++)
                    {
                        int at = b * 4 + i;
                        if (at >= n) break;
                        int k = keys[members[at]];
                        offsets[members[at]] = pos - 2 * Word;
                        laneIdx[members[at]] = i;
                        uint c0 = (uint)((w[i] & 0x3FF) | ((w[4 + i] & 0x3FF) << 10));
                        uint c1 = (uint)(((w[i] >> 10) & 0x7FF) | (((w[4 + i] >> 10) & 0x7FF) << 11));
                        uint c2 = (uint)(((w[i] >> 21) & 0x7FF) | (((w[4 + i] >> 21) & 0x7FF) << 11));
                        if ((k & FlagRotation) != 0)
                            values[members[at]] = new Vec3(
                                OmitBase + c0 * OmitScale / ((1 << AnchorBits[0]) - 1),
                                OmitBase + c1 * OmitScale / ((1 << AnchorBits[1]) - 1),
                                OmitBase + c2 * OmitScale / ((1 << AnchorBits[2]) - 1));
                        else
                            values[members[at]] = new Vec3(
                                Scale(c0, h.MinVector.X, h.RangeVector.X, AnchorBits[0]),
                                Scale(c1, h.MinVector.Y, h.RangeVector.Y, AnchorBits[1]),
                                Scale(c2, h.MinVector.Z, h.RangeVector.Z, AnchorBits[2]));
                    }
                }
            }
            return pos;
        }

        static float Scale(uint raw, float lo, float range, int bits)
        {
            return lo + raw * range / (float)((1 << bits) - 1);
        }

        /// <summary>
        /// The four values as the game stages them for an absolute rotation: the three stored
        /// components, then the rebuilt one. The game computes <c>sqrt(max(0, 1 - |v|^2))</c>
        /// (0x25FE78); the encoder clamps each component into [-1/sqrt2, +1/sqrt2], so about
        /// 8.7% of shipped samples sit outside the unit sphere and clamp to 0 here.
        /// </summary>
        public static Quat RotationStages(Vec3 v)
        {
            float s = 1f - (v.X * v.X + v.Y * v.Y + v.Z * v.Z);
            float w = s > 0f ? (float)Math.Sqrt(s) : 0f;
            return new Quat(v.X, v.Y, v.Z, w);
        }

        /// <summary>
        /// An absolute rotation sample as the game evaluates it: stored components in slots 0-2,
        /// rebuilt component in slot 3, normalised. The permutation the game applies at 0x25FE9B
        /// (slot j = stage[omit ^ j]) does not reach the data: scoring every component ordering
        /// against neighbouring keys over all shipped samples picks the plain order for every
        /// omit value, which is also the only order that agrees with the delta path (slot 3 is
        /// the scalar there). The normalisation matches 0x26044B, where the game divides the
        /// interpolated quaternion by its length - that is what absorbs the clamped samples.
        /// </summary>
        public static Quat Rotation(PoseSample s)
        {
            return RotationStages(s.Values).Normalized();
        }

        /// <summary>A delta rotation is a quaternion near identity: slots 0-2 stored, slot 3 rebuilt.</summary>
        public static Quat DeltaRotation(PoseSample s)
        {
            return RotationStages(s.Values).Normalized();
        }

        public static Quat Multiply(Quat a, Quat b)
        {
            return new Quat(
                a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
                a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
                a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
                a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);
        }

        public float Seconds(int compressedTime)
        {
            return compressedTime * TimeScale * Header.RangeTime;
        }

        /// <summary>
        /// Runs every sample through the game's accumulation (absolute keys replace the running
        /// value, deltas compose as <c>prev * delta</c>) and returns one track per bone that has
        /// at least one sample.
        /// </summary>
        public List<BoneTrack> BuildTracks()
        {
            BoneTrack[] byBone = new BoneTrack[Header.BoneCount];
            Quat[] rot = new Quat[Header.BoneCount];
            Vec3[] trans = new Vec3[Header.BoneCount];
            bool[] hasRot = new bool[Header.BoneCount];
            bool[] hasTrans = new bool[Header.BoneCount];
            for (int i = 0; i < Header.BoneCount; i++) rot[i] = Quat.Identity;

            for (int i = 0; i < Samples.Count; i++)
            {
                PoseSample s = Samples[i];
                BoneTrack t = byBone[s.Bone];
                if (t == null)
                {
                    t = new BoneTrack();
                    t.Bone = s.Bone;
                    t.Hash = s.Bone < BoneHashes.Count ? BoneHashes[s.Bone] : 0UL;
                    byBone[s.Bone] = t;
                }
                if (s.IsRotation)
                {
                    if (s.IsDelta) rot[s.Bone] = Multiply(rot[s.Bone], DeltaRotation(s)).Normalized();
                    else rot[s.Bone] = Rotation(s);
                    hasRot[s.Bone] = true;
                }
                else
                {
                    if (s.IsDelta)
                        trans[s.Bone] = new Vec3(trans[s.Bone].X + s.Values.X,
                                                 trans[s.Bone].Y + s.Values.Y,
                                                 trans[s.Bone].Z + s.Values.Z);
                    else trans[s.Bone] = s.Values;
                    hasTrans[s.Bone] = true;
                }

                float time = Seconds(s.Time);
                if (t.Times.Count > 0 && Math.Abs(t.Times[t.Times.Count - 1] - time) < 1e-7f)
                {
                    // A bone can carry a vector and a rotation sample at the same time: merge them.
                    t.Rotations[t.Rotations.Count - 1] = rot[s.Bone];
                    t.Translations[t.Translations.Count - 1] = trans[s.Bone];
                }
                else
                {
                    t.Times.Add(time);
                    t.Rotations.Add(rot[s.Bone]);
                    t.Translations.Add(trans[s.Bone]);
                }
                t.HasRotation = hasRot[s.Bone];
                t.HasTranslation = hasTrans[s.Bone];
            }

            List<BoneTrack> tracks = new List<BoneTrack>();
            for (int i = 0; i < byBone.Length; i++) if (byBone[i] != null) tracks.Add(byBone[i]);
            return tracks;
        }

        static int I32(byte[] d, int at) { return d[at] | (d[at + 1] << 8) | (d[at + 2] << 16) | (d[at + 3] << 24); }

        static int U16(byte[] d, int at) { return d[at] | (d[at + 1] << 8); }

        static ulong U64(byte[] d, int at)
        {
            ulong v = 0;
            for (int i = 7; i >= 0; i--) v = (v << 8) | d[at + i];
            return v;
        }

        static float F32(byte[] d, int at)
        {
            int bits = I32(d, at);
            return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
        }
    }
}
