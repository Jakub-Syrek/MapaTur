using FluentAssertions;

using MapaTur.Application.Terrain;

namespace MapaTur.Application.Tests.Terrain;

public sealed class OrthoStreamTests
{
    [Fact]
    public void Should_use_spare_budget_for_coarse_when_gpu_has_only_two_fine_slots()
    {
        var grid = new OrthoDetailGrid();
        var policy = new OrthoDetailResidencyPolicy(grid, 5000, 25, 400);
        var fine = new DetailLevelSpec(grid, policy, 40, 20, null);
        var coarse = new DetailLevelSpec(grid, policy, 10, 20, null);
        var planner = new TwoLevelDetailResidencyPolicy(fine, coarse, 200, 4);
        var focus = new MapaTur.Domain.Geography.GeoPoint(49.2, 20.07);

        var desired = planner.WithLimits(2, 15).Plan(focus, 0, 0, 0);

        (desired.FineCells.Count, desired.CoarseCells.Count).Should().Be((2, 12));
    }

    [Fact]
    public void Should_fit_evenly_sized_texture_arrays_inside_available_bytes()
    {
        long bytes = 128L * Bc1MipChain.ByteSize(4096) + 131L * Bc1MipChain.ByteSize(8192);
        var slots = OrthoStreamPolicy.Slots(bytes, 192, 128, 64);
        slots.Should().Be((129, 128));
    }

    [Fact]
    public void Should_keep_desktop_budget_and_use_identical_value_for_planning()
    {
        OrthoStreamPolicy.BudgetBytes(16L << 30).Should().Be((long)(0.78 * (16L << 30)));
    }

    [Theory]
    [InlineData(2L << 30, 4L << 30)]
    [InlineData(32L << 30, 14L << 30)]
    [InlineData(0L, 4L << 30)]
    public void Should_clamp_budget_between_four_and_fourteen_gigabytes(long dedicated, long expected)
    {
        OrthoStreamPolicy.BudgetBytes(dedicated).Should().Be(expected);
    }

    [Fact]
    public void Should_never_raise_hard_caps_when_limits_exceed_them()
    {
        var grid = new OrthoDetailGrid();
        var policy = new OrthoDetailResidencyPolicy(grid, 5000, 25, 400);
        var fine = new DetailLevelSpec(grid, policy, 1, 4, null);
        var coarse = new DetailLevelSpec(grid, policy, 1, 3, null);
        var planner = new TwoLevelDetailResidencyPolicy(fine, coarse, 1000, 2);
        var focus = new MapaTur.Domain.Geography.GeoPoint(49.2, 20.07);

        var desired = planner.WithLimits(1000, 1000).Plan(focus, 0, 0, 0);

        (desired.FineCells.Count <= 4 && desired.CoarseCells.Count <= 3).Should().BeTrue();
    }

    [Fact]
    public void Should_reserve_static_costs_without_hiding_fixed_one_metre_layer()
    {
        var quota = new OrthoMemoryPlan(16L << 30, 2L << 30, 928L << 20, 288L << 20, 1L << 30);
        quota.AvailableForDetail.Should().Be(OrthoStreamPolicy.BudgetBytes(16L << 30) - (2L << 30) - (1216L << 20));
    }

    [Fact]
    public void Should_account_for_geometry_if_it_exceeds_driver_headroom()
    {
        var quota = new OrthoMemoryPlan(8L << 30, 1L << 30, 512L << 20, 256L << 20, 3L << 30);
        quota.AvailableForDetail.Should().Be(3328L << 20);
    }

    [Fact]
    public void Should_never_have_negative_capacity_when_over_budget()
    {
        new OrthoMemoryPlan(4L << 30, 2L << 30, 1L << 30, 1L << 30, 1L << 30)
            .AvailableForDetail.Should().Be(0);
    }

    [Fact]
    public void Should_reserve_transfer_time_for_photos_when_the_mesh_queue_is_saturated()
    {
        var budget = new OrthoFrameBudget(6);
        budget.Charge(budget.MeshAllowance(true));
        budget.RemainingMs.Should().Be(3);
    }

    [Fact]
    public void Should_let_meshes_use_the_entire_budget_without_photo_work()
    {
        var budget = new OrthoFrameBudget(6);
        budget.MeshAllowance(false).Should().Be(6);
    }

    [Fact]
    public void Should_reset_upload_budget_and_count_independent_consumers_together()
    {
        var budget = new OrthoFrameBudget(6);
        budget.Charge(2.5);
        budget.Charge(3.5);
        budget.Exhausted.Should().BeTrue();
        budget.Reset();
        budget.RemainingMs.Should().Be(6);
    }

    [Fact]
    public void Should_rank_a_visible_resolvable_region_before_background_prefetch()
    {
        double priority = OrthoStreamPolicy.Priority(120, 1100, 0.05, true, false);
        priority.Should().BeGreaterThan(OrthoStreamPolicy.Priority(60, 1100, 0.05, false, false));
    }

    [Fact]
    public void Should_prioritize_close_fine_data_over_distant_tails_without_a_global_barrier()
    {
        OrthoStreamPolicy.Priority(20, 1100, 0.05, true, false)
            .Should().BeGreaterThan(OrthoStreamPolicy.Priority(3000, 1100, 0.05, true, true));
    }

    [Fact]
    public void Should_rank_by_footprint_as_zoom_changes()
    {
        OrthoStreamPolicy.Priority(250, 2200, 0.05, true, false)
            .Should().BeGreaterThan(OrthoStreamPolicy.Priority(250, 600, 0.05, true, false));
    }

    [Fact]
    public void Should_never_expose_regions_before_tail_and_both_fine_mips_are_complete()
    {
        var state = new OrthoPageState();
        state.TryStart(0).Should().BeFalse();
        state.TryStart(-1).Should().BeTrue();
        state.TryStart(-1).Should().BeFalse();
        state.Finish(-1, true);
        state.TryStart(15).Should().BeTrue();
        state.TryStart(15).Should().BeFalse();
        state.Ready.Should().Be(0);
        state.Finish(15, true);
        state.Ready.Should().Be(0x8000);
    }

    [Fact]
    public void Should_keep_valid_tail_on_read_failure_without_busy_retry()
    {
        var state = new OrthoPageState();
        state.TryStart(-1);
        state.Finish(-1, true);
        state.TryStart(3);
        state.Finish(3, false);
        state.TryStart(3).Should().BeFalse();
        state.Ready.Should().Be(0);
        state.TailReady.Should().BeTrue();
    }

    [Fact]
    public void Should_pack_top_bit_of_region_mask_without_sign_extending_lod()
    {
        var table = DetailCellSlotHash.Build([new DetailCellSlot(0, 0, 1, 200, 2, 0x8001)], 1, 1);
        table.PackedEntries[3].Should().Be(unchecked((int)0x800102C8));
        table.TryGet(0, 0, out _, out _, out byte lod).Should().BeTrue();
        lod.Should().Be(2);
    }

    [Fact]
    public void Should_reach_fine_mips_where_texels_are_at_most_four_pixels_wide_with_margin()
    {
        OrthoStreamPolicy.FineMipReachMeters(1304, 0.05).Should().BeApproximately(521.6, 1e-9);
    }

    [Fact]
    public void Should_scale_fine_mip_reach_with_texel_size()
    {
        OrthoStreamPolicy.FineMipReachMeters(1304, 0.25).Should().BeApproximately(2608, 1e-9);
    }

    [Fact]
    public void Should_keep_tail_and_allow_new_region_reads_after_full_slot_release()
    {
        var state = new OrthoPageState();
        state.TryStart(-1);
        state.Finish(-1, true);
        state.TryStart(4);
        state.Finish(4, true);

        state.ReleaseRegions();

        (state.TailReady, state.Ready, state.CanStart(4)).Should().Be((true, (ushort)0, true));
    }

    [Fact]
    public void Should_encode_tail_only_slots_above_the_full_slot_range()
    {
        int slot = OrthoTailSlots.Encode(5);
        (OrthoTailSlots.IsTail(slot), OrthoTailSlots.Layer(slot), OrthoTailSlots.IsTail(63)).Should().Be((true, 5, false));
    }

    [Fact]
    public void Should_size_the_tail_array_at_one_sixteenth_of_a_full_cell()
    {
        OrthoTailSlots.TailBytes(8192).Should().Be(Bc1MipChain.ByteSize(2048));
    }

    [Fact]
    public void Should_not_limit_fine_mips_before_the_focal_length_is_known()
    {
        OrthoStreamPolicy.FineMipReachMeters(0, 0.05).Should().Be(double.PositiveInfinity);
    }
}
