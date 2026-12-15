using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Lugworm.Core.Duet;
using Lugworm.Core.Robot;
using Xunit;

namespace Lugworm.Core.Tests;

/// <summary>The upload/start gates shared by the Print component and the Print
/// Console (WP2 "Shared gates"). The pure pieces are pinned outright; the pieces
/// that would need a live board are exercised up to the point where they must
/// refuse BEFORE touching the client, and the scripted board double proves no
/// request went out.</summary>
public class JobSafetyTests
{
    static DuetPollClient Make(FakeDuet fake) => new DuetPollClient(new DuetClientOptions
    {
        Host = "192.168.1.42",
        Handler = fake,
        RetryBaseDelayMs = 10,
    });

    static ObjectModelSnapshot Fresh() => new ObjectModelSnapshot { TakenUtc = DateTime.UtcNow };

    static RobotLimits Lim() => new RobotLimits { ReachMin = 235.0 };

    // ---- RemotePath -----------------------------------------------------------

    [Fact]
    public void RemotePath_SanitisesToSafeCharacters()
        => Assert.Equal("0:/gcodes/a_b_c.gcode", JobSafety.RemotePath("a b/c"));

    [Fact]
    public void RemotePath_EmptyOrNull_FallsBackToPrint()
    {
        Assert.Equal("0:/gcodes/print.gcode", JobSafety.RemotePath(""));
        Assert.Equal("0:/gcodes/print.gcode", JobSafety.RemotePath(null));
        Assert.Equal(JobSafety.RemotePath(null), JobSafety.RemotePath("print"));
    }

    // ---- IsActiveJobFile --------------------------------------------------------

    /// <summary>An upload to the remote path of the running job would overwrite the file
    /// the firmware is reading; the Files component's move/delete refusal uses the same rule.</summary>
    [Theory]
    [InlineData(MachineStatus.Processing, "0:/gcodes/part.gcode", true)]
    [InlineData(MachineStatus.Paused, "0:/gcodes/part.gcode", true)]
    [InlineData(MachineStatus.Simulating, "0:/gcodes/part.gcode", true)]
    [InlineData(MachineStatus.Processing, "0:/gcodes/PART.gcode", true)]
    [InlineData(MachineStatus.Processing, "0:/gcodes/other.gcode", false)]
    [InlineData(MachineStatus.Idle, "0:/gcodes/part.gcode", false)]
    public void IsActiveJobFile_MatchesTheRunningJobOnly(MachineStatus status, string path, bool expected)
    {
        var snap = new ObjectModelSnapshot
        {
            Status = status,
            Job = new JobState { FileName = " " + JobSafety.RemotePath("part") + " " },
        };
        Assert.Equal(expected, JobSafety.IsActiveJobFile(snap, path));
    }

    [Fact]
    public void IsActiveJobFile_NoJobOrSnapshot_IsFalse()
    {
        Assert.False(JobSafety.IsActiveJobFile(null, "0:/gcodes/part.gcode"));
        Assert.False(JobSafety.IsActiveJobFile(
            new ObjectModelSnapshot { Status = MachineStatus.Processing }, "0:/gcodes/part.gcode"));
    }

    // ---- StateGate.RefuseJobControl ---------------------------------------------

    [Fact]
    public void RefuseJobControl_NullSnapshot_AsksToConnect()
    {
        string? refusal = StateGate.RefuseJobControl(null, "pausing", allowedStatus: true);
        Assert.NotNull(refusal);
        Assert.Contains("connect", refusal, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RefuseJobControl_StatusNotAllowed_RefusesForThisState()
    {
        string? refusal = StateGate.RefuseJobControl(Fresh(), "pausing", allowedStatus: false);
        Assert.NotNull(refusal);
        Assert.Contains("not valid in this state", refusal);
    }

    [Fact]
    public void RefuseJobControl_FreshAndAllowed_Passes()
        => Assert.Null(StateGate.RefuseJobControl(Fresh(), "pausing", allowedStatus: true));

    // ---- EnsureFirmwareSafe -----------------------------------------------------

    [Fact]
    public void EnsureFirmwareSafe_ProfileError_RefusesBeforeTouchingTheClient()
    {
        var fake = new FakeDuet();
        var ex = Assert.Throws<DuetException>(() => JobSafety.EnsureFirmwareSafe(
            Fresh(), Make(fake), Lim(), RobotMechanism.Scara,
            sessionConfiguration: new ArmConfiguration(0, 0),
            validatedConfiguration: new ArmConfiguration(0, 0),
            profileError: "robot definition is unsupported"));
        Assert.Contains("refused", ex.Message);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void EnsureFirmwareSafe_ScaraWithoutSessionConfiguration_RequiresVerifiedHome()
    {
        var fake = new FakeDuet();
        var ex = Assert.Throws<DuetException>(() => JobSafety.EnsureFirmwareSafe(
            Fresh(), Make(fake), Lim(), RobotMechanism.Scara,
            sessionConfiguration: null,
            validatedConfiguration: new ArmConfiguration(0, 0),
            profileError: null));
        Assert.Contains("arm configuration is Unknown", ex.Message);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void EnsureFirmwareSafe_JobThatHomesFirst_DoesNotRequireASessionConfiguration()
    {
        // D9 (2026-09-09): the file's own full G28 establishes the configuration the
        // validator walked from; the tracked one is not a precondition for such a job.
        var fake = new FakeDuet();
        var ex = Record.Exception(() => JobSafety.EnsureFirmwareSafe(
            Fresh(), Make(fake), Lim(), RobotMechanism.Scara,
            sessionConfiguration: null,
            validatedConfiguration: ArmConfiguration.Unknown,
            profileError: null,
            jobHomesFirst: true));
        if (ex != null)
        {
            Assert.IsType<DuetException>(ex);
            Assert.DoesNotContain("arm configuration", ex.Message);   // a later probe gate, never this one
        }
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public void EnsureFirmwareSafe_ValidatedConfigurationUnknown_RequiresRevalidation()
    {
        var fake = new FakeDuet();
        var ex = Assert.Throws<DuetException>(() => JobSafety.EnsureFirmwareSafe(
            Fresh(), Make(fake), Lim(), RobotMechanism.Scara,
            sessionConfiguration: new ArmConfiguration(0, 0),
            validatedConfiguration: ArmConfiguration.Unknown,
            profileError: null));
        Assert.Contains("changed since validation", ex.Message);
        Assert.Empty(fake.Requests);
    }

    /// <summary>Maintainer decision 2026-12-10: the board's M669 differing from the robot
    /// definition (here A max 319.1 on the board, 295 in the definition, and other arm
    /// lengths) only warns on the component; it never refuses upload/start.</summary>
    [Fact]
    public async Task EnsureFirmwareSafe_KinematicsMismatch_DoesNotRefuse()
    {
        var fake = new FakeDuet();
        fake.On("rr_connect", FakeDuet.Json(
            "{\"err\":0,\"sessionTimeout\":8000,\"boardType\":\"duetwifi102\",\"sessionKey\":12345,\"apiLevel\":1}"));
        fake.On("rr_model", FakeDuet.Json("{\"key\":\"state\",\"flags\":\"vn\",\"result\":{\"status\":\"idle\"}}"));
        using var client = Make(fake);
        await client.ConnectAsync(CancellationToken.None);
        var lim = Lim();
        lim.J1Max = 295;
        lim.L1 = 500;
        Assert.NotEmpty(FirmwareLimitCheck.CompareKinematics(client.Kinematics!, lim));

        JobSafety.EnsureFirmwareSafe(Fresh(), client, lim, RobotMechanism.Scara,
            sessionConfiguration: new ArmConfiguration(0, 0),
            validatedConfiguration: new ArmConfiguration(0, 0),
            profileError: null);
    }

    // ---- CheckMotionAtGateAsync -------------------------------------------------

    [Fact]
    public async Task CheckMotionAtGate_BaselineUnprobed_ReportsInfoWithoutWarning()
    {
        var fake = new FakeDuet();
        var client = Make(fake);
        Assert.False(client.MotionBaselineProbed);
        var (notice, warned) = await JobSafety.CheckMotionAtGateAsync(
            client, new List<string> { "G1 X10 F1200" }, blockWarnings: true, CancellationToken.None);
        Assert.StartsWith("INFO: motion baseline unverified", notice);
        Assert.False(warned);
        Assert.Empty(fake.Requests);
    }
}
