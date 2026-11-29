using System;
using System.Collections.Generic;
using System.IO;

namespace TFM.Core.Meta
{
    /// <summary>
    /// A .landb language database: dialogue lines keyed by id. Each LanguageRes holds the speaker
    /// (mPrefix) and the text (mText, with {emotion} tags) in mResolvedLocalData.
    /// </summary>
    public sealed class LanguageDb
    {
        public readonly MetaFile File;
        readonly Dictionary<uint, MetaValue> _byId = new Dictionary<uint, MetaValue>();
        public bool Dirty;

        public LanguageDb(MetaFile file)
        {
            File = file;
            Index();
        }

        public static LanguageDb Load(string path) { return new LanguageDb(MetaFile.Load(path, "LanguageDB")); }

        public string Path { get { return File.SourcePath; } }

        public int Count { get { return _byId.Count; } }

        MetaValue Map { get { return File.Root["mLanguageResources"]; } }

        void Index()
        {
            _byId.Clear();
            MetaValue m = Map;
            if (m == null || m.Kind != MetaKind.Map) return;
            for (int i = 0; i < m.Items.Count; i++)
            {
                uint id = (uint)m.Keys[i].Bits;
                if (!_byId.ContainsKey(id)) _byId[id] = m.Items[i];
                MetaValue alias = m.Items[i]["mIDAlias"];
                // Lines can be referenced through an alias id as well.
                if (alias != null && alias.Bits != 0 && !_byId.ContainsKey((uint)alias.Bits)) _byId[(uint)alias.Bits] = m.Items[i];
            }
        }

        public bool Has(uint id) { return _byId.ContainsKey(id); }

        /// <summary>Every line's speaker and text (for word lists and searches).</summary>
        public IEnumerable<string> AllText()
        {
            foreach (MetaValue res in _byId.Values)
            {
                MetaValue l = Local(res);
                if (l == null) continue;
                if (l["mPrefix"] != null) yield return l["mPrefix"].Text;
                if (l["mText"] != null) yield return l["mText"].Text;
            }
        }

        public MetaValue Line(uint id)
        {
            MetaValue v;
            return _byId.TryGetValue(id, out v) ? v : null;
        }

        static MetaValue Local(MetaValue res) { return res != null ? res["mResolvedLocalData"] : null; }

        public string Speaker(uint id)
        {
            MetaValue l = Local(Line(id));
            return l != null && l["mPrefix"] != null ? l["mPrefix"].Text : null;
        }

        public string Text(uint id)
        {
            MetaValue l = Local(Line(id));
            return l != null && l["mText"] != null ? l["mText"].Text : null;
        }

        /// <summary>Changes a line's text. Returns false when the id is not in this database.</summary>
        public bool SetText(uint id, string text)
        {
            MetaValue l = Local(Line(id));
            if (l == null || l["mText"] == null) return false;
            if (l["mText"].Text == text) return true;
            l["mText"].Text = text;
            Dirty = true;
            return true;
        }

        public bool SetSpeaker(uint id, string speaker)
        {
            MetaValue l = Local(Line(id));
            if (l == null || l["mPrefix"] == null) return false;
            if (l["mPrefix"].Text == speaker) return true;
            l["mPrefix"].Text = speaker;
            Dirty = true;
            return true;
        }

        /// <summary>The voice file handle of a line (CRC64 of the .wav name), or 0.</summary>
        public ulong VoiceHash(uint id)
        {
            MetaValue r = Line(id);
            MetaValue v = r != null ? r["mhVoiceData"] : null;
            return v != null ? v.Bits : 0;
        }

        /// <summary>
        /// Adds a line by copying an existing entry. New ids continue from the highest id in this file,
        /// which keeps them inside the project's id space; the voice and animation handles are cleared.
        /// Returns 0 and a reason when the file has no entry to copy.
        /// </summary>
        public uint AddLine(string speaker, string text, out string why)
        {
            why = null;
            MetaValue map = Map;
            if (map == null || map.Kind != MetaKind.Map || map.Items.Count == 0)
            {
                why = "the language file has no entries to copy";
                return 0;
            }
            uint max = 0;
            for (int i = 0; i < map.Items.Count; i++)
            {
                uint id = (uint)map.Keys[i].Bits;
                if (id > max) max = id;
            }
            uint newId = max + 1;
            while (Has(newId)) newId++;

            MetaValue tpl = null;
            for (int i = 0; i < map.Items.Count; i++)
                if (map.Items[i]["mResolvedLocalData"] != null) { tpl = map.Items[i]; break; }
            if (tpl == null)
            {
                why = "no entry has resolved text to copy";
                return 0;
            }

            MetaValue res = tpl.Clone();
            Set(res, "mID", newId);
            Set(res, "mIDAlias", 0u);
            Set(res, "mhAnimation", 0UL);
            Set(res, "mhVoiceData", 0UL);
            MetaValue len = res["mLengthOverride"];
            if (len != null) len.AsFloat = 0f;
            MetaValue name = res["mResName"];
            if (name != null) name.Bits = HashDatabase.Crc64("line_" + newId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            MetaValue loc = res["mResolvedLocalData"];
            if (loc != null)
            {
                MetaValue pre = loc["mPrefix"];
                if (pre != null) pre.Text = speaker ?? "";
                MetaValue tx = loc["mText"];
                if (tx != null) tx.Text = text ?? "";
            }
            MetaValue local = res["mLocalData"];
            if (local != null && local.Items != null) local.Items.Clear(); // resolved data carries the text

            map.Keys.Add(MetaValue.NewInt("uint32", newId));
            map.Items.Add(res);
            Index();
            Dirty = true;
            return newId;
        }

        /// <summary>Every line id in this file (map keys, not aliases), ascending.</summary>
        public List<uint> AllIds()
        {
            List<uint> ids = new List<uint>();
            MetaValue m = Map;
            if (m == null || m.Kind != MetaKind.Map) return ids;
            for (int i = 0; i < m.Keys.Count; i++) ids.Add((uint)m.Keys[i].Bits);
            ids.Sort();
            return ids;
        }

        /// <summary>Removes a line by its map key. Returns false when the id is not a key of this file.</summary>
        public bool RemoveLine(uint id)
        {
            MetaValue m = Map;
            if (m == null || m.Kind != MetaKind.Map) return false;
            for (int i = 0; i < m.Keys.Count; i++)
            {
                if ((uint)m.Keys[i].Bits != id) continue;
                m.Keys.RemoveAt(i);
                m.Items.RemoveAt(i);
                Index();
                Dirty = true;
                return true;
            }
            return false;
        }

        /// <summary>Length override in seconds (0 = use the voice length), or 0 when the field is missing.</summary>
        public float LengthOverride(uint id)
        {
            MetaValue r = Line(id);
            MetaValue l = r != null ? r["mLengthOverride"] : null;
            return l != null ? l.AsFloat : 0f;
        }

        public bool SetLengthOverride(uint id, float seconds)
        {
            MetaValue r = Line(id);
            MetaValue l = r != null ? r["mLengthOverride"] : null;
            if (l == null) return false;
            if (l.AsFloat == seconds) return true;
            l.AsFloat = seconds;
            Dirty = true;
            return true;
        }

        /// <summary>The line's resource name hash (mResName), or 0.</summary>
        public ulong ResName(uint id)
        {
            MetaValue r = Line(id);
            MetaValue n = r != null ? r["mResName"] : null;
            return n != null ? n.Bits : 0UL;
        }

        /// <summary>The line's alias id (mIDAlias), or 0.</summary>
        public uint Alias(uint id)
        {
            MetaValue r = Line(id);
            MetaValue a = r != null ? r["mIDAlias"] : null;
            return a != null ? (uint)a.Bits : 0u;
        }

        static void Set(MetaValue res, string field, uint v)
        {
            MetaValue f = res[field];
            if (f != null) f.Bits = v;
        }

        static void Set(MetaValue res, string field, ulong v)
        {
            MetaValue f = res[field];
            if (f != null) f.Bits = v;
        }

        public void Save()
        {
            File.Save(File.SourcePath);
            Dirty = false;
        }

        /// <summary>
        /// Language files that belong to a dialogue: "&lt;dlog name&gt;_&lt;language&gt;.landb" in each
        /// folder, English first. Returns existing paths only.
        /// </summary>
        public static List<string> CandidatesFor(string dlogPath, IList<string> extraFolders)
        {
            List<string> found = new List<string>();
            if (string.IsNullOrEmpty(dlogPath)) return found;
            string stem = System.IO.Path.GetFileNameWithoutExtension(dlogPath);
            List<string> folders = new List<string>();
            string dir = System.IO.Path.GetDirectoryName(dlogPath);
            if (!string.IsNullOrEmpty(dir)) folders.Add(dir);
            if (extraFolders != null) for (int i = 0; i < extraFolders.Count; i++) if (!string.IsNullOrEmpty(extraFolders[i])) folders.Add(extraFolders[i]);
            for (int f = 0; f < folders.Count; f++)
            {
                if (!Directory.Exists(folders[f])) continue;
                string english = System.IO.Path.Combine(folders[f], stem + "_english.landb");
                if (System.IO.File.Exists(english) && !Contains(found, english)) found.Add(english);
                string[] any;
                try { any = Directory.GetFiles(folders[f], stem + "_*.landb"); }
                catch { continue; }
                for (int i = 0; i < any.Length; i++) if (!Contains(found, any[i])) found.Add(any[i]);
            }
            return found;
        }

        static bool Contains(List<string> list, string p)
        {
            for (int i = 0; i < list.Count; i++) if (string.Equals(list[i], p, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }
}
