using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

/// <summary>
/// Binary tile format written by Tools/annecy/bake_annecy.py (version 1, little endian). Pure parsing: no Unity
/// objects are created here, so it runs on a worker thread and in EditMode tests.
///
///   "VVA1" u16 version, i32 i, i32 j, i32 lod, u8 sectionCount, then sections:
///   mesh   (kind 1 terrain, 2 buildings, 3 roads, 4 water): u8 kind, u32 vertexCount, u8 submeshCount,
///          f32[3*vc] positions (tile-local), f32[2*vc] uv, then per submesh: u8 material, u32 indexCount, u32[] indices
///   trees  (kind 5): u8 kind, u32 n, n x (f32 x, y, z, scale, u8 type)
///   labels (kind 6): u8 kind, u16 n, n x (f32 x, y, z, headingDeg, u16 byteLen, utf8)
///   texture file t_i_j_tex.bin: "VVAX" u16 w, u16 h, RGB24 rows bottom-up.
/// </summary>
public static class ValVertAnnecyTile
{
    public const int Version = 1;
    public enum Kind : byte { Terrain = 1, Buildings = 2, Roads = 3, Water = 4, Trees = 5, Labels = 6 }

    public sealed class MeshSection
    {
        public Kind kind;
        public Vector3[] positions;
        public Vector2[] uv;
        public byte[] materials;
        public int[][] indices;
        public int TriangleCount { get { int n = 0; foreach (var i in indices) n += i.Length / 3; return n; } }
    }

    public struct Tree { public Vector3 position; public float scale; public byte type; }
    public struct Label { public Vector3 position; public float heading; public string text; }

    public sealed class Data
    {
        public int i, j, lod;
        public readonly List<MeshSection> meshes = new List<MeshSection>();
        public Tree[] trees = Array.Empty<Tree>();
        public Label[] labels = Array.Empty<Label>();
        public int TriangleCount { get { int n = 0; foreach (var m in meshes) n += m.TriangleCount; return n; } }
    }

    public static Data Parse(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, false);
        using var r = new BinaryReader(ms);
        if (r.ReadByte() != 'V' || r.ReadByte() != 'V' || r.ReadByte() != 'A' || r.ReadByte() != '1')
            throw new InvalidDataException("not an Annecy tile (magic)");
        int ver = r.ReadUInt16();
        if (ver != Version) throw new InvalidDataException("unsupported Annecy tile version " + ver);
        var d = new Data { i = r.ReadInt32(), j = r.ReadInt32(), lod = r.ReadInt32() };
        int n = r.ReadByte();
        for (int s = 0; s < n; s++)
        {
            var kind = (Kind)r.ReadByte();
            switch (kind)
            {
                case Kind.Terrain: case Kind.Buildings: case Kind.Roads: case Kind.Water:
                    d.meshes.Add(ReadMesh(r, kind)); break;
                case Kind.Trees:
                {
                    int c = (int)r.ReadUInt32(); var t = new Tree[c];
                    for (int k = 0; k < c; k++)
                    { t[k].position = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); t[k].scale = r.ReadSingle(); t[k].type = r.ReadByte(); }
                    d.trees = t; break;
                }
                case Kind.Labels:
                {
                    int c = r.ReadUInt16(); var l = new Label[c];
                    for (int k = 0; k < c; k++)
                    {
                        l[k].position = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); l[k].heading = r.ReadSingle();
                        int len = r.ReadUInt16(); l[k].text = Encoding.UTF8.GetString(r.ReadBytes(len));
                    }
                    d.labels = l; break;
                }
                default: throw new InvalidDataException("unknown section kind " + (int)kind);
            }
        }
        return d;
    }

    static MeshSection ReadMesh(BinaryReader r, Kind kind)
    {
        int vc = (int)r.ReadUInt32(); int sm = r.ReadByte();
        var m = new MeshSection { kind = kind, positions = new Vector3[vc], uv = new Vector2[vc], materials = new byte[sm], indices = new int[sm][] };
        for (int k = 0; k < vc; k++) m.positions[k] = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        for (int k = 0; k < vc; k++) m.uv[k] = new Vector2(r.ReadSingle(), r.ReadSingle());
        for (int s = 0; s < sm; s++)
        {
            m.materials[s] = r.ReadByte(); int ic = (int)r.ReadUInt32(); var idx = new int[ic];
            for (int k = 0; k < ic; k++)
            {
                uint v = r.ReadUInt32();
                if (v >= (uint)vc) throw new InvalidDataException($"index {v} >= vertexCount {vc}");
                idx[k] = (int)v;
            }
            m.indices[s] = idx;
        }
        return m;
    }

    /// <summary>Landcover texture (RGB24, bottom-up rows).</summary>
    public static byte[] ParseTexture(byte[] bytes, out int w, out int h)
    {
        if (bytes.Length < 8 || bytes[0] != 'V' || bytes[1] != 'V' || bytes[2] != 'A' || bytes[3] != 'X') throw new InvalidDataException("not an Annecy texture");
        w = BitConverter.ToUInt16(bytes, 4); h = BitConverter.ToUInt16(bytes, 6);
        if (bytes.Length != 8 + w * h * 3) throw new InvalidDataException("texture size mismatch");
        var px = new byte[w * h * 3]; Buffer.BlockCopy(bytes, 8, px, 0, px.Length); return px;
    }
}
