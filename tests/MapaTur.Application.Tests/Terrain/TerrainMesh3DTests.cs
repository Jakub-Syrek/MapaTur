using System.Numerics;

using FluentAssertions;

using MapaTur.Application.Terrain;
using MapaTur.Domain.Geography;
using MapaTur.Domain.Terrain;

namespace MapaTur.Application.Tests.Terrain;

public sealed class TerrainMesh3DTests
{
    private static DemRaster BuildFlatRaster(int cols, int rows, float elevation = 1000f)
    {
        var samples = new float[cols * rows];
        Array.Fill(samples, elevation);
        var bounds = new MapBounds(
            new GeoPoint(49.0, 19.0),
            new GeoPoint(50.0, 20.0));
        return new DemRaster(cols, rows, bounds, samples);
    }

    [Fact]
    public void Build_ShouldShareOnlyReadOnlyTopologyAcrossIdenticalGrids()
    {
        var first = TerrainMesh3D.Build(BuildFlatRaster(9, 7));
        var second = TerrainMesh3D.Build(BuildFlatRaster(9, 7, 2222f));

        bool shared = first.IndexSpan.Overlaps(second.IndexSpan);
        first.Indices[0] = 8;

        shared.Should().BeTrue();
        first.IndexSpan[0].Should().Be(8);
        second.IndexSpan[0].Should().Be(0);
    }

    [Fact]
    public void Build_ShouldPublishOneSkirtTopologyAcrossConcurrentBuilders()
    {
        var raster = BuildFlatRaster(71, 37);
        var options = new TerrainMeshOptions { SkirtDepthMeters = 6f };
        var meshes = new TerrainMesh3D[12];

        Parallel.For(0, meshes.Length, i => meshes[i] = TerrainMesh3D.Build(raster, options));
        var plain = TerrainMesh3D.Build(raster);

        meshes.All(m => m.IndexSpan.Overlaps(meshes[0].IndexSpan)).Should().BeTrue();
        meshes[0].IndexSpan.Length.Should().Be(plain.IndexSpan.Length + (6 * ((2 * (71 + 37)) - 4)));
    }

    [Fact]
    public void Rebuild_ShouldRestoreUploadAttributesAndKeepProjectionAfterPoolReuse()
    {
        var raster = BuildFlatRaster(18, 19);
        var mesh = TerrainMesh3D.Build(raster);
        var camera = new Camera3D { Distance = 50000f, PitchRadians = MathF.PI / 3 };
        var projected = Terrain3DProjection.Project(mesh, camera, 800, 600);
        var expected = mesh.BaseColors.ToArray();

        mesh.ReturnBuffersToPool();
        TerrainMesh3D.Build(BuildFlatRaster(18, 19, 2300f)).ReturnBuffersToPool();
        var after = Terrain3DProjection.Project(mesh, camera, 800, 600);
        var rebuilt = TerrainMesh3D.Build(raster);

        projected.VisibleIndices.Should().NotBeEmpty();
        after.VisibleIndices.Should().Equal(projected.VisibleIndices);
        after.ScreenVertices.Should().Equal(projected.ScreenVertices);
        rebuilt.HasUploadBuffers.Should().BeTrue();
        rebuilt.BaseColors.Should().Equal(expected);
        rebuilt.IndexSpan.SequenceEqual(mesh.IndexSpan).Should().BeTrue();
    }

    [Fact]
    public void Build_ShouldKeepSameLengthDifferentGridsAndHolesDistinct()
    {
        var wide = TerrainMesh3D.Build(BuildFlatRaster(9, 7));
        var tall = TerrainMesh3D.Build(BuildFlatRaster(7, 9));
        var raster = BuildFlatRaster(9, 7);
        raster.Samples[10] = raster.NoDataValue;

        var holed = TerrainMesh3D.Build(raster);

        wide.IndexSpan[2].Should().Be(9);
        tall.IndexSpan[2].Should().Be(7);
        holed.IndexSpan.Length.Should().BeLessThan(wide.IndexSpan.Length);
        holed.IndexSpan.Contains(10u).Should().BeFalse();
    }

    [Fact]
    public void Build_FromTwoByTwoRaster_ProducesFourVerticesAndTwoTriangles()
    {
        var raster = BuildFlatRaster(2, 2);

        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);

        mesh.Vertices.Length.Should().Be(4);
        mesh.Colors.Length.Should().Be(4);
        mesh.Normals.Length.Should().Be(4);
        mesh.Indices.Length.Should().Be(6, "two triangles × three indices each");
    }

    private static (byte R, byte G, byte B) Rgb(uint argb)
        => ((byte)((argb >> 16) & 0xFF), (byte)((argb >> 8) & 0xFF), (byte)(argb & 0xFF));

    [Fact]
    public void Build_BaseColorsAreUnshadedHypsometric()
    {
        var raster = BuildFlatRaster(2, 2, elevation: 1000f);

        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);

        mesh.BaseColors.Length.Should().Be(4);
        mesh.BaseColors[0].Should().Be(TerrainMesh3D.HypsometricColor(1000f),
            "the base colour is the pure elevation tint, with no Lambert shading baked in (the GPU shades per-pixel)");
    }

    [Fact]
    public void Build_ColorsAreShadedDarkerThanBaseColors()
    {
        // A flat raster still shades below full brightness: lambert(dot(up, NW-sun)) < 1, so the
        // baked per-vertex colour is darker than the unshaded base on every channel.
        var raster = BuildFlatRaster(2, 2, elevation: 1000f);

        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);

        var (br, bg, bb) = Rgb(mesh.BaseColors[0]);
        var (sr, sg, sb) = Rgb(mesh.Colors[0]);
        mesh.Colors[0].Should().NotBe(mesh.BaseColors[0]);
        sr.Should().BeLessThanOrEqualTo(br);
        sg.Should().BeLessThanOrEqualTo(bg);
        sb.Should().BeLessThanOrEqualTo(bb);
    }

    [Fact]
    public void BuildTiles_DefaultOrthoGrid_AllTilesUseCellZeroWithFullUv()
    {
        var raster = BuildFlatRaster(300, 300); // forces multiple mesh tiles at maxTileSide 255

        var tiles = TerrainMesh3D.BuildTiles(raster);

        tiles.Should().OnlyContain(t => t.OrthoTileIndex == 0, "a 1x1 ortho grid has a single texture");
        tiles.SelectMany(t => t.TexCoords).Min().Should().BeApproximately(0f, 1e-6f);
        tiles.SelectMany(t => t.TexCoords).Max().Should().BeApproximately(1f, 1e-6f);
    }

    [Fact]
    public void BuildTiles_TwoByOneOrthoGrid_AssignsCellIndicesAndLocalUv()
    {
        var raster = BuildFlatRaster(200, 100);

        var tiles = TerrainMesh3D.BuildTiles(raster, maxTileSide: 255, orthoGridCols: 2, orthoGridRows: 1);

        tiles.Select(t => t.OrthoTileIndex).Distinct().OrderBy(i => i).Should().Equal(0, 1);
        // Each cell's UV is local: u spans the full [0,1] within its own half, not 0..0.5.
        foreach (var t in tiles)
        {
            int n = t.TexCoords.Length / 2;
            float minU = Enumerable.Range(0, n).Select(i => t.TexCoords[i * 2]).Min();
            float maxU = Enumerable.Range(0, n).Select(i => t.TexCoords[i * 2]).Max();
            minU.Should().BeApproximately(0f, 1e-6f);
            maxU.Should().BeApproximately(1f, 1e-6f);
        }
    }

    [Fact]
    public void Build_TexCoordsMapCornersAcrossFullRaster()
    {
        // 2x2 raster → 4 vertices in row-major order: NW, NE, SW, SE. UV spans [0,1]² with the
        // north-west corner at (0,0) and the south-east corner at (1,1), so an ortho image drapes
        // edge-to-edge over the terrain.
        var raster = BuildFlatRaster(2, 2);

        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);

        mesh.TexCoords.Length.Should().Be(4 * 2, "two floats (u,v) per vertex");
        // NW vertex (index 0).
        mesh.TexCoords[0].Should().Be(0f);
        mesh.TexCoords[1].Should().Be(0f);
        // SE vertex (index 3).
        mesh.TexCoords[6].Should().Be(1f);
        mesh.TexCoords[7].Should().Be(1f);
    }

    [Fact]
    public void Build_ExposesLightDirectionAndAmbientFromOptions()
    {
        var raster = BuildFlatRaster(2, 2);
        var opts = new TerrainMeshOptions
        {
            LightDirection = Vector3.Normalize(new Vector3(1f, 0f, 1f)),
            AmbientFactor = 0.5f,
        };

        TerrainMesh3D mesh = TerrainMesh3D.Build(raster, opts);

        mesh.LightDirection.X.Should().BeApproximately(opts.LightDirection.X, 1e-5f);
        mesh.LightDirection.Y.Should().BeApproximately(opts.LightDirection.Y, 1e-5f);
        mesh.LightDirection.Z.Should().BeApproximately(opts.LightDirection.Z, 1e-5f);
        mesh.AmbientFactor.Should().Be(0.5f);
    }

    [Fact]
    public void Build_VertexAtNorthwestCorner_HasNegativeXPositiveY()
    {
        var raster = BuildFlatRaster(2, 2, elevation: 1500f);

        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);

        // Row 0, column 0 = north-west corner. Center is bbox center, so NW is -X +Y in world meters.
        Vector3 nw = mesh.Vertices[0];
        nw.X.Should().BeLessThan(0f);
        nw.Y.Should().BeGreaterThan(0f);
    }

    [Fact]
    public void Build_ZCoordinateScalesWithVerticalExaggeration()
    {
        var raster = BuildFlatRaster(2, 2, elevation: 1000f);
        var opts1 = new TerrainMeshOptions { VerticalExaggeration = 1.0f };
        var opts2 = new TerrainMeshOptions { VerticalExaggeration = 3.0f };

        TerrainMesh3D mesh1 = TerrainMesh3D.Build(raster, opts1);
        TerrainMesh3D mesh2 = TerrainMesh3D.Build(raster, opts2);

        float z1 = mesh1.Vertices[0].Z;
        float z2 = mesh2.Vertices[0].Z;
        z2.Should().BeApproximately(3f * z1, 1e-3f);
    }

    [Fact]
    public void Build_AllIndicesAreValid()
    {
        var raster = BuildFlatRaster(4, 3);

        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);

        foreach (uint index in mesh.Indices)
        {
            index.Should().BeLessThan((uint)mesh.Vertices.Length);
        }
    }

    [Fact]
    public void Build_TriangleCountMatchesGridCells()
    {
        var raster = BuildFlatRaster(5, 4);

        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);

        // (cols - 1) × (rows - 1) cells, each split into 2 triangles.
        int expectedTriangles = (5 - 1) * (4 - 1) * 2;
        (mesh.Indices.Length / 3).Should().Be(expectedTriangles);
    }

    private static DemRaster BuildRaster(int cols, int rows, Func<int, int, float> elevation)
    {
        var samples = new float[cols * rows];
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                samples[(r * cols) + c] = elevation(c, r);
            }
        }

        var bounds = new MapBounds(new GeoPoint(49.0, 19.0), new GeoPoint(50.0, 20.0));
        return new DemRaster(cols, rows, bounds, samples);
    }

    [Fact]
    public void BuildTiles_WithOrthoCoverage_GeoReferencesUvAndPicksCellByGeo()
    {
        // The raster is a small SUB-REGION sitting inside ortho cell (col 2, row 1) of a 4×2 coverage
        // (lon [19.5,19.75], lat [49.0,49.1]). Its texCoords must be geo-referenced into that cell, and its
        // OrthoTileIndex must be the geo cell (row*cols+col = 6) — not [0,1] local to the tile.
        var coverage = new OrthoCoverage(
            new MapBounds(new GeoPoint(49.0, 19.0), new GeoPoint(49.2, 20.0)), GridCols: 4, GridRows: 2);
        var raster = new DemRaster(3, 3, new MapBounds(new GeoPoint(49.02, 19.55), new GeoPoint(49.08, 19.70)), new float[9]);

        TerrainMesh3D tile = TerrainMesh3D.BuildTiles(
            raster, new TerrainMeshOptions { VerticalExaggeration = 1f }, orthoCoverage: coverage)[0];

        tile.OrthoTileIndex.Should().Be((1 * 4) + 2);
        tile.TexCoords[0].Should().BeApproximately(0.2f, 1e-3f);  // NW vertex U
        tile.TexCoords[1].Should().BeApproximately(0.2f, 1e-3f);  // NW vertex V (north → smaller V, not flipped)
        tile.TexCoords[16].Should().BeApproximately(0.8f, 1e-3f); // SE vertex U (index 8 → ×2)
        tile.TexCoords[17].Should().BeApproximately(0.8f, 1e-3f); // SE vertex V
    }

    [Fact]
    public void BuildTiles_NullOrthoCoverage_KeepsLegacyLocalUv()
    {
        // Regression guard: without a coverage, texCoords stay [0,1] local to the tile (corner→0, corner→1).
        var raster = BuildFlatRaster(3, 3);

        TerrainMesh3D tile = TerrainMesh3D.BuildTiles(raster)[0];

        tile.TexCoords[0].Should().BeApproximately(0f, 1e-4f);
        tile.TexCoords[1].Should().BeApproximately(0f, 1e-4f);
        tile.TexCoords[16].Should().BeApproximately(1f, 1e-4f);
        tile.TexCoords[17].Should().BeApproximately(1f, 1e-4f);
    }

    [Fact]
    public void BuildTiles_WiderNormalRadius_SoftensASharpSpike_WithoutMovingHeights()
    {
        // One raised cell on flat ground. At radius 1 the cells next to it get a very steep normal (a hard
        // facet); a wider radius spreads that gradient over a longer baseline, so the steepest normal is less
        // steep — softer shading. The elevation data (vertex Z) is identical: only the normals change.
        DemRaster spike = BuildRaster(11, 11, (c, r) => (c == 5 && r == 5) ? 200f : 0f);

        TerrainMesh3D sharp = TerrainMesh3D.BuildTiles(spike, new TerrainMeshOptions { VerticalExaggeration = 1f, NormalSmoothingRadius = 1 })[0];
        TerrainMesh3D soft = TerrainMesh3D.BuildTiles(spike, new TerrainMeshOptions { VerticalExaggeration = 1f, NormalSmoothingRadius = 2 })[0];

        sharp.Normals.Min(n => n.Z).Should().BeLessThan(soft.Normals.Min(n => n.Z),
            "a wider normal radius makes the steepest facet shallower (softer shading)");
        soft.Vertices.Select(v => v.Z).Should().Equal(sharp.Vertices.Select(v => v.Z),
            "heights are the source of truth — normal smoothing must not move any vertex");
    }

    [Fact]
    public void BuildTiles_NormalRadius_LeavesAPlanarSlopeNormalUnchanged()
    {
        // A linear ramp has one true normal everywhere; central differences give it exactly at any radius.
        DemRaster slope = BuildRaster(11, 11, (c, _) => 20f * c);

        TerrainMesh3D r1 = TerrainMesh3D.BuildTiles(slope, new TerrainMeshOptions { VerticalExaggeration = 1f, NormalSmoothingRadius = 1 })[0];
        TerrainMesh3D r3 = TerrainMesh3D.BuildTiles(slope, new TerrainMeshOptions { VerticalExaggeration = 1f, NormalSmoothingRadius = 3 })[0];

        Vector3 centre1 = r1.Normals[(5 * 11) + 5];
        Vector3 centre3 = r3.Normals[(5 * 11) + 5];
        centre3.X.Should().BeApproximately(centre1.X, 1e-4f);
        centre3.Y.Should().BeApproximately(centre1.Y, 1e-4f);
        centre3.Z.Should().BeApproximately(centre1.Z, 1e-4f);
    }

    [Fact]
    public void Build_NormalsArePointingUpForFlatTerrain()
    {
        var raster = BuildFlatRaster(3, 3);

        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);

        foreach (Vector3 normal in mesh.Normals)
        {
            normal.Z.Should().BeApproximately(1f, 1e-3f);
            normal.X.Should().BeApproximately(0f, 1e-3f);
            normal.Y.Should().BeApproximately(0f, 1e-3f);
        }
    }

    [Theory]
    [InlineData(500.0)]   // Lowland — should be greenish.
    [InlineData(2500.0)]  // Peak — should be near-white.
    public void HypsometricColor_ReturnsOpaqueArgb(double elevationMeters)
    {
        uint argb = TerrainMesh3D.HypsometricColor(elevationMeters);

        uint alpha = (argb >> 24) & 0xFF;
        alpha.Should().Be(0xFF);
    }

    [Fact]
    public void HypsometricColor_LowElevationIsGreener()
    {
        uint low = TerrainMesh3D.HypsometricColor(700.0);

        uint r = (low >> 16) & 0xFF;
        uint g = (low >> 8) & 0xFF;
        g.Should().BeGreaterThan(r, "low elevations are green");
    }

    [Fact]
    public void Build_FromTatryScaleRaster_SucceedsWhenVertexCountFitsUshort()
    {
        // 256×86 = 22 016 vertices (well under 65 536), but the index buffer is
        // 255×85×2×3 = 130 050 ushorts long. Long buffer is fine; only the *values*
        // must fit in ushort. The validation must gate on vertex count, not buffer length.
        var raster = BuildFlatRaster(256, 86);

        Action act = () => TerrainMesh3D.Build(raster);

        act.Should().NotThrow();
    }

    [Fact]
    public void Build_WhenVertexCountExceeds16BitLimit_StillSucceedsWith32BitIndices()
    {
        // 257×256 = 65 792 vertices — past the OLD 16-bit (ushort.MaxValue + 1 = 65 536) single-mesh cap. Indices
        // are now 32-bit, so a single mesh addresses far more — this no longer throws. (P1: a full 256² baked tile
        // plus its skirt is one mesh / one draw call instead of being split into four.)
        var raster = BuildFlatRaster(257, 256);

        Action act = () => TerrainMesh3D.Build(raster);

        act.Should().NotThrow();
    }

    [Fact]
    public void BuildTiles_RasterWithinLimit_ReturnsSingleTileMatchingBuild()
    {
        var raster = BuildFlatRaster(8, 8, elevation: 1200f);

        var tiles = TerrainMesh3D.BuildTiles(raster);
        TerrainMesh3D single = TerrainMesh3D.Build(raster);

        tiles.Should().HaveCount(1);
        tiles[0].Vertices.Length.Should().Be(single.Vertices.Length);
        tiles[0].Vertices[0].Should().Be(single.Vertices[0]);
        tiles[0].Indices.Length.Should().Be(single.Indices.Length);
    }

    [Fact]
    public void BuildTiles_RasterLargerThanUshortLimit_SplitsIntoTilesEachWithinLimit()
    {
        // 400×400 = 160 000 vertices — far past the 65 536 single-mesh cap that Build rejects.
        var raster = BuildFlatRaster(400, 400);

        var tiles = TerrainMesh3D.BuildTiles(raster);

        tiles.Count.Should().BeGreaterThan(1);
        foreach (var tile in tiles)
        {
            tile.Vertices.Length.Should().BeLessThanOrEqualTo(ushort.MaxValue + 1);
            foreach (uint index in tile.Indices)
            {
                ((int)index).Should().BeLessThan(tile.Vertices.Length);
            }
        }
    }

    [Fact]
    public void BuildTiles_AdjacentTiles_ShareSeamVertexPositions()
    {
        // 300 columns > 255 → splits horizontally at column 255. Both tiles must place that seam
        // column at the identical world position, or the surface shows a crack between them.
        var raster = BuildFlatRaster(300, 4, elevation: 1500f);

        var tiles = TerrainMesh3D.BuildTiles(raster);

        tiles.Should().HaveCount(2);
        // tile 0 covers columns [0..255] (tileCols = 256); its last column (local index 255 in row 0)
        // is the seam. tile 1 covers [255..299]; its first column (local index 0 in row 0) is the seam.
        Vector3 seamFromTile0 = tiles[0].Vertices[255];
        Vector3 seamFromTile1 = tiles[1].Vertices[0];
        seamFromTile1.Should().Be(seamFromTile0);
    }

    [Fact]
    public void BuildTiles_EveryTileCarriesFullRasterBoundsAndExaggeration()
    {
        var raster = BuildFlatRaster(400, 300);
        var opts = new TerrainMeshOptions { VerticalExaggeration = 2.5f };

        var tiles = TerrainMesh3D.BuildTiles(raster, opts);

        foreach (var tile in tiles)
        {
            tile.Bounds.Should().Be(raster.Bounds);
            tile.VerticalExaggeration.Should().Be(2.5f);
        }
    }

    [Fact]
    public void BuildTiles_TileTrianglesSumToWholeGridWithNoDoubleCounting()
    {
        var raster = BuildFlatRaster(300, 300);

        var tiles = TerrainMesh3D.BuildTiles(raster);

        int totalTriangles = tiles.Sum(t => t.Indices.Length / 3);
        totalTriangles.Should().Be((300 - 1) * (300 - 1) * 2);
    }

    [Fact]
    public void BuildTiles_RejectsNonPositiveMaxTileSide()
    {
        var raster = BuildFlatRaster(4, 4);

        Action act = () => TerrainMesh3D.BuildTiles(raster, maxTileSide: 0);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Build_ExposesVerticalExaggerationFromOptions()
    {
        var raster = BuildFlatRaster(2, 2);
        var opts = new TerrainMeshOptions { VerticalExaggeration = 3.5f };

        TerrainMesh3D mesh = TerrainMesh3D.Build(raster, opts);

        mesh.VerticalExaggeration.Should().Be(3.5f);
    }

    [Fact]
    public void GeoToWorld_AtBboxCenter_ReturnsOriginXY()
    {
        var raster = BuildFlatRaster(2, 2);
        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);
        var centerLat = (raster.North + raster.South) / 2.0;
        var centerLon = (raster.East + raster.West) / 2.0;

        Vector3 world = mesh.GeoToWorld(new GeoPoint(centerLat, centerLon), elevationMeters: 0f);

        world.X.Should().BeApproximately(0f, 1f);
        world.Y.Should().BeApproximately(0f, 1f);
    }

    [Fact]
    public void GeoToWorld_PointEastOfCenter_HasPositiveX()
    {
        var raster = BuildFlatRaster(2, 2);
        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);
        var centerLat = (raster.North + raster.South) / 2.0;
        // raster spans west..east = 19..20, so 19.8 is east of center 19.5.
        var p = new GeoPoint(centerLat, 19.8);

        Vector3 world = mesh.GeoToWorld(p, elevationMeters: 0f);

        world.X.Should().BeGreaterThan(0f);
    }

    [Fact]
    public void GeoToWorld_PointNorthOfCenter_HasPositiveY()
    {
        var raster = BuildFlatRaster(2, 2);
        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);
        var centerLon = (raster.East + raster.West) / 2.0;
        // raster spans south..north = 49..50, so 49.8 is north of center 49.5.
        var p = new GeoPoint(49.8, centerLon);

        Vector3 world = mesh.GeoToWorld(p, elevationMeters: 0f);

        world.Y.Should().BeGreaterThan(0f);
    }

    [Fact]
    public void GeoToWorld_ElevationIsScaledByVerticalExaggeration()
    {
        var raster = BuildFlatRaster(2, 2);
        var opts = new TerrainMeshOptions { VerticalExaggeration = 4f };
        TerrainMesh3D mesh = TerrainMesh3D.Build(raster, opts);
        var centerLat = (raster.North + raster.South) / 2.0;
        var centerLon = (raster.East + raster.West) / 2.0;

        Vector3 world = mesh.GeoToWorld(new GeoPoint(centerLat, centerLon), elevationMeters: 100f);

        world.Z.Should().BeApproximately(400f, 1e-3f);
    }

    [Fact]
    public void WorldToGeo_AtOrigin_ReturnsBboxCenter()
    {
        var raster = BuildFlatRaster(2, 2);
        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);
        var centerLat = (raster.North + raster.South) / 2.0;
        var centerLon = (raster.East + raster.West) / 2.0;

        GeoPoint geo = mesh.WorldToGeo(Vector3.Zero);

        geo.Latitude.Should().BeApproximately(centerLat, 1e-6);
        geo.Longitude.Should().BeApproximately(centerLon, 1e-6);
    }

    [Fact]
    public void WorldToGeo_PositiveX_IsEastOfCenter()
    {
        var raster = BuildFlatRaster(2, 2);
        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);
        var centerLon = (raster.East + raster.West) / 2.0;

        GeoPoint geo = mesh.WorldToGeo(new Vector3(5000f, 0f, 0f));

        geo.Longitude.Should().BeGreaterThan(centerLon);
    }

    [Fact]
    public void WorldToGeo_PositiveY_IsNorthOfCenter()
    {
        var raster = BuildFlatRaster(2, 2);
        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);
        var centerLat = (raster.North + raster.South) / 2.0;

        GeoPoint geo = mesh.WorldToGeo(new Vector3(0f, 5000f, 0f));

        geo.Latitude.Should().BeGreaterThan(centerLat);
    }

    [Fact]
    public void WorldToGeo_RoundTripsWithGeoToWorld()
    {
        var raster = BuildFlatRaster(2, 2);
        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);
        // An off-centre point well inside the raster bbox (spans 49..50, 19..20).
        var original = new GeoPoint(49.7, 19.3);

        Vector3 world = mesh.GeoToWorld(original, elevationMeters: 0f);
        GeoPoint roundTripped = mesh.WorldToGeo(world);

        roundTripped.Latitude.Should().BeApproximately(original.Latitude, 1e-4);
        roundTripped.Longitude.Should().BeApproximately(original.Longitude, 1e-4);
    }

    [Fact]
    public void WorldToGeo_IgnoresElevationComponent()
    {
        var raster = BuildFlatRaster(2, 2);
        TerrainMesh3D mesh = TerrainMesh3D.Build(raster);

        GeoPoint atZeroZ = mesh.WorldToGeo(new Vector3(1000f, 2000f, 0f));
        GeoPoint atHighZ = mesh.WorldToGeo(new Vector3(1000f, 2000f, 9999f));

        atHighZ.Latitude.Should().BeApproximately(atZeroZ.Latitude, 1e-9);
        atHighZ.Longitude.Should().BeApproximately(atZeroZ.Longitude, 1e-9);
    }

    [Fact]
    public void HypsometricColor_HighElevationIsLight()
    {
        uint high = TerrainMesh3D.HypsometricColor(2500.0);

        uint r = (high >> 16) & 0xFF;
        uint g = (high >> 8) & 0xFF;
        uint b = high & 0xFF;
        r.Should().BeGreaterThan(200);
        g.Should().BeGreaterThan(200);
        b.Should().BeGreaterThan(200);
    }
}