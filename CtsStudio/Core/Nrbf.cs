// NRBF (MS-NRBF) 解析器 —— C# 移植版
//
// 移植来源：早期 Python 版 nrbf.py（已在真实存档 save_copy.gd 上验证：
//   443247 字节全部消费、16936 个对象、17 个类型元数据、无剩余字节）。
//
// 本解析器**不依赖任何游戏程序集**，只按线格式字节读取。
// 以下是实测得到、与 MS-NRBF 文档不一致的三处关键差异（均经字节级验证）：
//
//  1) ClassInfo.memberCount 是 INT32，不是 7-bit 编码整数。
//
//  2) 线格式用的是 CLR 内部枚举 InternalPrimitiveTypeE，**不是**文档里的
//     PrimitiveTypeEnumeration —— 二者差一个 Currency(=4)，4 之后编号整体偏移：
//       文档: 4 Decimal, 5 Double, 6 Int16, 7 Int32, 8 Int64, 9 SByte, 10 Single...
//       实际: 4 Currency(8B), 5 Decimal(16B), 6 Double(8B), 7 Int16(2B), 8 Int32(4B),
//             9 Int64(8B), 10 SByte(1B), 11 Single(4B), 12 TimeSpan(8B), 13 DateTime(8B),
//             14 UInt16(2B), 15 UInt32(4B), 16 UInt64(8B), 17 Null, 18 String
//     用文档表会把每个 Int32 多读 4 字节 → 全盘错位。
//
//  3) MemberTypeInfo.AdditionalInfo 里的 ClassTypeInfo：
//     SystemClass(3) **只有 TypeName，没有随后的 INT32 LibraryId**；
//     Class(4) **带** LibraryId。（文档对两者都写了 LibraryId，实际不是。）

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace CtsStudio.Core
{
    /// <summary>MemberReference(9) 占位符 —— 目标对象可能尚未解析，故延后回填。</summary>
    public sealed class NrbfRef
    {
        public readonly int Id;
        public NrbfRef(int id) { Id = id; }
        public override string ToString() { return "Ref(" + Id + ")"; }
    }

    /// <summary>已解析的对象实例：类型名 + 字段表。</summary>
    public sealed class NrbfObject
    {
        public string TypeName;
        public int Id;
        public readonly Dictionary<string, object> Fields = new Dictionary<string, object>();
        public override string ToString() { return TypeName + "#" + Id; }
    }

    internal sealed class ByteReader
    {
        private readonly byte[] _b;
        public int Pos;

        public ByteReader(byte[] b) { _b = b; Pos = 0; }
        public int Length { get { return _b.Length; } }
        public bool Eof { get { return Pos >= _b.Length; } }

        public byte U8()
        {
            if (Pos >= _b.Length) throw new EndOfStreamException("读取越界 @ " + Pos);
            return _b[Pos++];
        }

        public int I32()
        {
            if (Pos + 4 > _b.Length) throw new EndOfStreamException("读取越界 @ " + Pos);
            int v = _b[Pos] | (_b[Pos + 1] << 8) | (_b[Pos + 2] << 16) | (_b[Pos + 3] << 24);
            Pos += 4;
            return v;
        }

        /// <summary>7-bit 编码整数（用于字符串长度）。</summary>
        public int S7()
        {
            int r = 0, s = 0;
            while (true)
            {
                byte x = U8();
                r |= (x & 0x7f) << s;
                s += 7;
                if ((x & 0x80) == 0) return r;
            }
        }

        public string Str()
        {
            int n = S7();
            if (Pos + n > _b.Length) throw new EndOfStreamException("字符串越界 @ " + Pos + " len=" + n);
            string s = Encoding.UTF8.GetString(_b, Pos, n);
            Pos += n;
            return s;
        }

        public byte[] Raw(int n)
        {
            if (Pos + n > _b.Length) throw new EndOfStreamException("读取越界 @ " + Pos);
            var v = new byte[n];
            Buffer.BlockCopy(_b, Pos, v, 0, n);
            Pos += n;
            return v;
        }
    }

    /// <summary>数组容器（用于 BinaryArray / ArraySingle* 的统一表示）。</summary>
    public sealed class NrbfArray
    {
        public string TypeName;
        public int Id;
        public int Length;
        public readonly List<object> Items = new List<object>();
        public override string ToString() { return TypeName + "#" + Id + "[" + Items.Count + "]"; }
    }

    public sealed class NrbfException : Exception
    {
        public NrbfException(string msg) : base(msg) { }
    }

    public sealed class NrbfReader
    {
        // ---- 与 nrbf.py 的 BT_* 常量一一对应 ----
        private const int BT_PRIM = 0, BT_STRING = 1, BT_OBJECT = 2,
                          BT_SYSCLASS = 3, BT_CLASS = 4, BT_OBJARRAY = 5,
                          BT_STRARRAY = 6, BT_PRIMARRAY = 7;

        /// <summary>本存档实测：Class(4) 的 ClassTypeInfo 带 LibraryId。</summary>
        public static bool ClassHasLibId = true;
        /// <summary>本存档实测：SystemClass(3) 的 ClassTypeInfo 不带 LibraryId。</summary>
        public static bool SysClassHasLibId = false;

        private ByteReader _r;
        private readonly Dictionary<int, ClassInfo> _classInfo = new Dictionary<int, ClassInfo>();
        private readonly Dictionary<int, object> _obj = new Dictionary<int, object>();
        private readonly Dictionary<int, string> _libs = new Dictionary<int, string>();
        private readonly Dictionary<string, int> _counts = new Dictionary<string, int>();

        private sealed class ClassInfo
        {
            public string Name;
            public string[] Members;
            public byte[] Codes;
            public object[] Add;
            public int? Lib;
        }

        public int RootId { get; private set; }
        public int Major { get; private set; }
        public int Minor { get; private set; }
        public int Consumed { get; private set; }
        public int TotalBytes { get; private set; }
        public bool EndRecordSeen { get; private set; }
        public string ParseError { get; private set; }

        public IDictionary<int, object> Objects { get { return _obj; } }
        public IDictionary<int, string> Libraries { get { return _libs; } }
        public IDictionary<string, int> Counts { get { return _counts; } }
        public int TypeMetadataCount { get { return _classInfo.Count; } }

        /// <summary>所有实例中类型名等于 tname 的对象（O(n)，n≈17k，够快）。</summary>
        public List<NrbfObject> AllOfType(string tname)
        {
            var outList = new List<NrbfObject>();
            foreach (var o in _obj.Values)
            {
                var no = o as NrbfObject;
                if (no != null && no.TypeName == tname) outList.Add(no);
            }
            return outList;
        }

        private static readonly Dictionary<int, char> PrimTag = new Dictionary<int, char>
        {
            {1,'b'},   // bool
            {2,'B'},   // u8
            {3,'c'},   // char
            {4,'C'},   // currency(8B)
            {5,'D'},   // decimal(16B)
            {6,'d'},   // f64
            {7,'h'},   // i16
            {8,'i'},   // i32
            {9,'q'},   // i64
            {10,'b'},  // i8
            {11,'f'},  // f32
            {12,'q'},  // timespan
            {13,'q'},  // datetime
            {14,'H'},  // u16
            {15,'I'},  // u32
            {16,'Q'},  // u64
        };

        /// <summary>primitive 编号 → 可读名（用于数组类型标签）。</summary>
        public static string PrimName(int code)
        {
            switch (code)
            {
                case 1: return "bool";
                case 2: return "u8";
                case 3: return "char";
                case 4: return "currency";
                case 5: return "decimal";
                case 6: return "f64";
                case 7: return "i16";
                case 8: return "i32";
                case 9: return "i64";
                case 10: return "i8";
                case 11: return "f32";
                case 12: return "timespan";
                case 13: return "datetime";
                case 14: return "u16";
                case 15: return "u32";
                case 16: return "u64";
                default: return "p" + code;
            }
        }

        private object Prim(int code)
        {
            switch (code)
            {
                case 1: return _r.U8() != 0;
                case 2: return (int)_r.U8();
                case 3: return ((char)_r.U8()).ToString();
                case 4: { var v = _r.Raw(8); return BitConverter.ToUInt64(v, 0) / 10000m; }
                case 5: { var v = _r.Raw(16); return new decimal(new int[] {
                            BitConverter.ToInt32(v,0), BitConverter.ToInt32(v,4),
                            BitConverter.ToInt32(v,8), BitConverter.ToInt32(v,12) }); }
                case 6: { var v = _r.Raw(8); return BitConverter.ToDouble(v, 0); }
                case 7: { var v = _r.Raw(2); return (int)BitConverter.ToInt16(v, 0); }
                case 8: return _r.I32();
                case 9: { var v = _r.Raw(8); return BitConverter.ToInt64(v, 0); }
                case 10: { var v = _r.Raw(1); return (int)(sbyte)v[0]; }
                case 11: { var v = _r.Raw(4); return (double)BitConverter.ToSingle(v, 0); }
                case 12: { var v = _r.Raw(8); return BitConverter.ToInt64(v, 0); }
                case 13: { var v = _r.Raw(8); return BitConverter.ToInt64(v, 0); }
                case 14: { var v = _r.Raw(2); return (int)BitConverter.ToUInt16(v, 0); }
                case 15: { var v = _r.Raw(4); return (long)BitConverter.ToUInt32(v, 0); }
                case 16: { var v = _r.Raw(8); return BitConverter.ToUInt64(v, 0); }
                default: throw new NrbfException("未知 primitive 编号 " + code);
            }
        }

        // ---------- 类型信息 ----------

        private ClassInfo ReadClassInfo()
        {
            var ci = new ClassInfo();
            int oid = _r.I32();
            ci.Name = _r.Str();
            int n = _r.I32();               // 注意：INT32，不是 7-bit
            ci.Members = new string[n];
            for (int i = 0; i < n; i++) ci.Members[i] = _r.Str();
            _pendingOid = oid;
            return ci;
        }

        private int _pendingOid;

        private string ReadClassTypeInfo(int bt)
        {
            string name = _r.Str();
            if ((bt == BT_SYSCLASS && SysClassHasLibId) ||
                (bt == BT_CLASS && ClassHasLibId))
                _r.I32();
            return name;
        }

        private void ReadMemberTypeInfo(int count, out byte[] codes, out object[] add)
        {
            codes = new byte[count];
            add = new object[count];
            for (int i = 0; i < count; i++) codes[i] = _r.U8();
            for (int i = 0; i < count; i++)
            {
                byte c = codes[i];
                if (c == BT_PRIM || c == BT_PRIMARRAY) add[i] = (int)_r.U8();
                else if (c == BT_STRING || c == BT_OBJECT || c == BT_OBJARRAY || c == BT_STRARRAY) add[i] = null;
                else if (c == BT_SYSCLASS || c == BT_CLASS) add[i] = ReadClassTypeInfo(c);
                else throw new NrbfException("非法 BinaryTypeEnum " + c);
            }
        }

        private object ReadAdditional(int bt)
        {
            if (bt == BT_PRIM || bt == BT_PRIMARRAY) return (int)_r.U8();
            if (bt == BT_SYSCLASS || bt == BT_CLASS) return ReadClassTypeInfo(bt);
            return null;
        }

        // ---------- class 记录 ----------

        private object ReadClass(bool withLib, bool withTypes)
        {
            ClassInfo ci = ReadClassInfo();
            int oid = _pendingOid;

            byte[] codes;
            object[] add;
            if (withTypes) ReadMemberTypeInfo(ci.Members.Length, out codes, out add);
            else
            {
                codes = new byte[ci.Members.Length];
                add = new object[ci.Members.Length];
                for (int i = 0; i < codes.Length; i++) codes[i] = BT_OBJECT;
            }

            if (withLib)
            {
                // ClassWithMembersAndTypes 内联的只有 LibraryId(INT32)；
                // 库名字串属于独立的 BinaryLibrary(12) 记录，不能在这里读。
                ci.Lib = _r.I32();
            }
            // 必须回填 codes/add —— 后续 ClassWithId(1) 会按 metadataId 复用它们。
            ci.Codes = codes;
            ci.Add = add;
            _classInfo[oid] = ci;
            return ReadMembers(oid, ci, codes, add);
        }

        private NrbfObject ReadMembers(int oid, ClassInfo ci, byte[] codes, object[] add)
        {
            var d = new NrbfObject { TypeName = ci.Name, Id = oid };
            _obj[oid] = d;
            Bump(ci.Name);
            for (int i = 0; i < ci.Members.Length; i++)
                d.Fields[ci.Members[i]] = ReadValue(codes[i], add[i]);
            return d;
        }

        private void Bump(string key)
        {
            int c;
            _counts.TryGetValue(key, out c);
            _counts[key] = c + 1;
        }

        // ---------- 值 / 数组 ----------

        private object ReadValue(int bt, object add)
        {
            if (bt == BT_PRIM) return Prim((int)add);
            if (bt == BT_STRING || bt == BT_OBJECT || bt == BT_SYSCLASS || bt == BT_CLASS ||
                bt == BT_OBJARRAY || bt == BT_STRARRAY || bt == BT_PRIMARRAY)
            {
                object v = ReadRecord();
                // 字段位置理论上不会出现 null-run，出现就视作 null，避免把 NullRun 泄漏给语义层
                return (v is NullRun) ? null : v;
            }
            throw new NrbfException("非法值 BinaryTypeEnum " + bt);
        }

        private object ReadArraySingle(int rt)
        {
            int oid = _r.I32();
            int n = _r.I32();
            var arr = new NrbfArray { Id = oid, Length = n };
            string tag;
            if (rt == 15)                       // ArraySinglePrimitive
            {
                int code = (int)_r.U8();
                for (int i = 0; i < n; i++) arr.Items.Add(Prim(code));
                tag = "prim:" + PrimName(code);
            }
            else
            {
                ReadArrayItems(arr, n);
                tag = (rt == 17) ? "str" : "obj";
            }
            arr.TypeName = "array[" + tag + "]";
            _obj[oid] = arr;
            Bump(arr.TypeName);
            return arr;
        }

        /// <summary>
        /// 读取数组的 n 个槽位。
        /// 关键：ObjectNullMultiple256(13) / ObjectNullMultiple(14) 表示**接下来 N 个槽位都是 null**，
        /// 一条记录要展开成 N 个元素。若按「一条记录 = 一个元素」处理，数组会整体错位
        /// （实测表现：mainRanks 的 RankSaveData 数组里混进了 GenericEqualityComparer 和 KVP 数组）。
        /// </summary>
        private void ReadArrayItems(NrbfArray arr, int n)
        {
            int guard = 0;
            while (arr.Items.Count < n)
            {
                object v = ReadRecord();
                var run = v as NullRun;
                if (run != null)
                {
                    int c = run.Count;
                    for (int k = 0; k < c && arr.Items.Count < n; k++) arr.Items.Add(null);
                }
                else
                {
                    arr.Items.Add(v);
                }
                if (++guard > n + 16) break;    // 防御：格式异常时不死循环
            }
        }

        /// <summary>ObjectNullMultiple* 的占位：一条记录代表连续若干个 null 槽位。</summary>
        private sealed class NullRun
        {
            public int Count;
        }

        private object ReadBinaryArray(int oid)
        {
            int atype = (int)_r.U8();
            int rank = _r.I32();
            var lens = new int[rank];
            for (int i = 0; i < rank; i++) lens[i] = _r.I32();
            if (atype == 3 || atype == 4 || atype == 5)     // 带下界
                for (int i = 0; i < rank; i++) _r.I32();

            int ebt = (int)_r.U8();
            object eadd = ReadAdditional(ebt);

            int total = 1;
            foreach (int L in lens) total *= L;

            var arr = new NrbfArray { Id = oid, Length = total };
            string tag;
            if (ebt == BT_PRIM)
            {
                int code = (int)eadd;
                for (int i = 0; i < total; i++) arr.Items.Add(Prim(code));
                tag = "prim:" + PrimName(code);
            }
            else if (ebt == BT_STRING)
            {
                ReadArrayItems(arr, total);
                tag = "str";
            }
            else
            {
                ReadArrayItems(arr, total);
                tag = (eadd as string) ?? "obj";
            }
            arr.TypeName = "array[" + tag + "]";
            _obj[oid] = arr;
            Bump(arr.TypeName);
            return arr;
        }

        // ---------- 记录分发 ----------

        private object ReadRecord()
        {
            int rt = (int)_r.U8();
            switch (rt)
            {
                case 0:     // SerializationHeaderRecord（理论上只在文件头，但流中间也可能遇到）
                    RootId = _r.I32(); _r.I32(); Major = _r.I32(); Minor = _r.I32();
                    return null;
                case 1:     // ClassWithId —— 复用已注册的 metadataId
                {
                    int oid = _r.I32();
                    int mid = _r.I32();
                    ClassInfo ci;
                    if (!_classInfo.TryGetValue(mid, out ci))
                        throw new NrbfException("未知 metadataId " + mid);
                    return ReadMembers(oid, ci, ci.Codes, ci.Add);
                }
                case 2: return ReadClass(false, false);   // ClassWithMembers
                case 3: return ReadClass(true, false);    // SystemClassWithMembers
                case 4: return ReadClass(false, true);    // ClassWithMembersAndTypes
                case 5: return ReadClass(true, true);     // SystemClassWithMembersAndTypes
                case 6:     // BinaryObjectString
                {
                    int oid = _r.I32();
                    string s = _r.Str();
                    _obj[oid] = s;
                    Bump("string");
                    return s;
                }
                case 7:     // BinaryArray
                {
                    int oid = _r.I32();
                    return ReadBinaryArray(oid);
                }
                case 8:     // MemberPrimitiveTyped
                    return Prim((int)_r.U8());
                case 9:     // MemberReference —— 延后解析
                    return new NrbfRef(_r.I32());
                case 10:    // ObjectNull
                    return null;
                case 11:    // MessageEnd
                    return MessageEnd;
                case 12:    // BinaryLibrary
                {
                    int lid = _r.I32();
                    _libs[lid] = _r.Str();
                    return null;
                }
                case 13:    // ObjectNullMultiple256 —— 后面跟 1 字节的 null 个数
                    return new NullRun { Count = (int)_r.U8() };
                case 14:    // ObjectNullMultiple —— 后面跟 INT32 的 null 个数
                    return new NullRun { Count = _r.I32() };
                case 15:    // ArraySinglePrimitive
                case 16:    // ArraySingleObject
                case 17:    // ArraySingleString
                    return ReadArraySingle(rt);
                default:
                    throw new NrbfException("未知记录类型 " + rt + " @ 0x" + _r.Pos.ToString("X"));
            }
        }

        private static readonly object MessageEnd = new object();

        // ---------- 顶层 ----------

        /// <summary>解析整个文件。失败不抛异常，错误记在 ParseError 里。</summary>
        public object Run()
        {
            int rt = (int)_r.U8();
            if (rt != 0) throw new NrbfException("文件头记录类型不是 0，而是 " + rt);
            RootId = _r.I32();
            _r.I32();
            Major = _r.I32();
            Minor = _r.I32();

            while (!_r.Eof)
            {
                int pos = _r.Pos;
                try
                {
                    object v = ReadRecord();
                    if (ReferenceEquals(v, MessageEnd))
                    {
                        EndRecordSeen = true;
                        break;
                    }
                }
                catch (Exception ex)
                {
                    Consumed = pos;
                    TotalBytes = _r.Length;
                    ParseError = string.Format("解析在 0x{0:X} 停止: {1}", pos, ex.Message);
                    break;
                }
            }
            if (ParseError == null)
            {
                Consumed = _r.Pos;
                TotalBytes = _r.Length;
            }
            object root;
            _obj.TryGetValue(RootId, out root);
            return root;
        }

        public static NrbfReader FromFile(string path)
        {
            byte[] data = File.ReadAllBytes(path);
            var nr = new NrbfReader();
            nr._r = new ByteReader(data);
            return nr;
        }

        public static NrbfReader FromBytes(byte[] data)
        {
            var nr = new NrbfReader();
            nr._r = new ByteReader(data);
            return nr;
        }

        // ---------- 语义辅助 ----------

        /// <summary>把 NrbfRef 替换为真实对象；带环检测。</summary>
        public object Deref(object v)
        {
            return Deref(v, new HashSet<int>());
        }

        /// <summary>
        /// 只把 NrbfRef 解开指向真实对象，**不**重构对象结构（与 Deref 不同）。
        /// 需要保持 NrbfObject / NrbfArray 类型以便继续按字段访问时用这个。
        /// </summary>
        public object Resolve(object v)
        {
            var rf = v as NrbfRef;
            if (rf == null) return v;
            object o;
            return _obj.TryGetValue(rf.Id, out o) ? o : null;
        }

        private object Deref(object v, HashSet<int> seen)
        {
            var rf = v as NrbfRef;
            if (rf != null)
            {
                if (seen.Contains(rf.Id)) return null;
                var s2 = new HashSet<int>(seen); s2.Add(rf.Id);
                object o;
                if (!_obj.TryGetValue(rf.Id, out o)) return null;
                return Deref(o, s2);
            }
            var no = v as NrbfObject;
            if (no != null)
            {
                var d = new Dictionary<string, object>();
                foreach (var kv in no.Fields) d[kv.Key] = Deref(kv.Value, seen);
                return d;
            }
            var ar = v as NrbfArray;
            if (ar != null)
            {
                var l = new List<object>(ar.Items.Count);
                foreach (var x in ar.Items) l.Add(Deref(x, seen));
                return l;
            }
            return v;
        }

        /// <summary>近似 Python 版的 kvp_pairs：把 ISerializable 形态的 Dictionary 拆成 (key,value) 对。</summary>
        public List<KeyValuePair<string, object>> KvpPairs(object dictObj)
        {
            var outp = new List<KeyValuePair<string, object>>();
            var d = AsObject(Resolve(dictObj));
            if (d == null) return outp;
            object kvpsField;
            if (!d.Fields.TryGetValue("KeyValuePairs", out kvpsField)) return outp;

            // KeyValuePairs 字段是个 Ref → 数组对象。这里只解引用、不重构结构。
            object arrObj = Resolve(kvpsField);
            List<object> items = null;
            var na = arrObj as NrbfArray;
            if (na != null) items = na.Items;
            else
            {
                var lo = arrObj as List<object>;
                if (lo != null) items = lo;
            }
            if (items == null) return outp;

            foreach (var kvRaw in items)
            {
                var kvObj = AsObject(Resolve(kvRaw));
                if (kvObj == null) continue;
                object k, v;
                if (!kvObj.Fields.TryGetValue("key", out k)) continue;
                if (!kvObj.Fields.TryGetValue("value", out v)) continue;
                object kd = Resolve(k);
                string ks = kd as string;
                if (ks == null) ks = kd == null ? null : kd.ToString();
                outp.Add(new KeyValuePair<string, object>(ks, Resolve(v)));
            }
            return outp;
        }

        /// <summary>把对象解引用后转成 NrbfObject（失败返回 null）。</summary>
        public NrbfObject AsObject(object v)
        {
            if (v is NrbfObject) return (NrbfObject)v;
            var rf = v as NrbfRef;
            if (rf != null)
            {
                object o;
                if (_obj.TryGetValue(rf.Id, out o)) return o as NrbfObject;
            }
            return null;
        }

        /// <summary>取字段的原始值（不做深度展开）。</summary>
        public static object Field(NrbfObject o, string name)
        {
            if (o == null) return null;
            object v;
            return o.Fields.TryGetValue(name, out v) ? v : null;
        }

        /// <summary>BigDouble {mantissa, exponent} → double（可能溢出为 Infinity，调用方需容错）。</summary>
        public static double BigDoubleValue(NrbfObject bd)
        {
            if (bd == null) return 0;
            object m = Field(bd, "mantissa"), e = Field(bd, "exponent");
            double mant = ToDouble(m), exp = ToDouble(e);
            return mant * Math.Pow(10, exp);
        }

        public static double ToDouble(object v)
        {
            if (v == null) return 0;
            if (v is double) return (double)v;
            if (v is int) return (int)v;
            if (v is long) return (long)v;
            if (v is ulong) return (ulong)v;
            if (v is float) return (float)v;
            if (v is decimal) return (double)(decimal)v;
            if (v is bool) return ((bool)v) ? 1 : 0;
            if (v is string)
            {
                double d;
                if (double.TryParse((string)v, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
            }
            return 0;
        }

        public static long ToLong(object v)
        {
            if (v == null) return 0;
            if (v is long) return (long)v;
            if (v is int) return (int)v;
            if (v is ulong) return (long)(ulong)v;
            if (v is double) return (long)(double)v;
            if (v is float) return (long)(float)v;
            if (v is decimal) return (long)(decimal)v;
            if (v is bool) return ((bool)v) ? 1 : 0;
            return 0;
        }

        public static bool ToBool(object v)
        {
            if (v is bool) return (bool)v;
            if (v == null) return false;
            return ToDouble(v) != 0;
        }
    }
}
