using System.Buffers.Binary;
using System.Text.Json;
using CoreVeyX.App.Services;
using CoreVeyX.Core.Analytics;
using CoreVeyX.Core.Export;
using CoreVeyX.Core.Models;
using CoreVeyX.Core.Parsers;
using CoreVeyX.Infrastructure.Diagnostics;
using CoreVeyX.Infrastructure.Hardware;
using Xunit;
using MonitorService = CoreVeyX.Infrastructure.Hardware.LibreHardwareMonitorService;

namespace CoreVeyX.Tests;

// Antigravity PHASE2-MATRIX. All observations are synthetic, including the native log bytes.
public sealed class PhaseTwoIntegrationTests
{
    private static StorageDriveInfo Parse(object source) =>
        SmartCtlJsonParser.ParseDriveInfo(JsonSerializer.Serialize(source))!;

    private static StorageDriveInfo Scsi(object log, object? grown = null) => Parse(new
    {
        device = new { protocol = "SCSI" }, scsi_model_name = "Synthetic SAS", rotation_rate = 7200,
        smart_status = new { passed = true }, scsi_error_counter_log = log, scsi_grown_defect_list = grown
    });

    private static object Bucket(object n) => new { total_uncorrected_errors = n };
    private static int? Score(StorageDriveInfo drive) => HealthScoreCalculator.Evaluate(new HardwareSnapshot
    {
        Cpu = new CpuMetrics { PackageTemperatureC = 35 }, StorageDrives = [drive]
    }).OverallScore;

    [Fact]
    public void S01_ScsiReadWriteVerifyRemainDistinct()
    {
        var drive = Scsi(new { read = Bucket(0), write = Bucket("4"), verify = Bucket(3) }, 0);
        Assert.Equal(new long?[] { 0,4,3 }, drive.SmartAttributes.Where(a => a.Id is >= 0x84 and <= 0x86).Select(a => a.RawValue));
        Assert.Equal(7, drive.MediaErrors);
        Assert.Equal(70, Score(drive));
        Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(drive).IsHardBlockedCritical);
    }

    [Fact]
    public void S02_ScsiDefectsUseProtocolLabelsAndBoundaries()
    {
        foreach (int n in new[] { 1,10,11,12 })
        {
            var drive = Scsi(new { read = Bucket(0) }, n);
            Assert.Equal(n > 10 ? HealthState.Critical : HealthState.Warning, drive.HealthState);
            Assert.Contains("SCSI grown defects", drive.HealthSummary);
            var row = CoreVeyX.App.ViewModels.DriveDisplayRow.FromDrive(drive,TemperatureUnit.Celsius);
            Assert.Equal("Grown defects: ", row.DefectLabel);
            Assert.Contains(row.BuildSpecificationRows(), x => x.Property == "SCSI Grown Defect List");
            Assert.DoesNotContain("reallocat", drive.HealthSummary + string.Join(" ", drive.SmartWarnings), StringComparison.OrdinalIgnoreCase);
            Assert.False(DriveBenchmarkSafetyPolicy.EvaluateDrive(drive).IsSafeToBenchmark);
            Assert.Contains(DriveIdentityResolver.BuildComparisonTable(null, DriveIdentityResolver.FromStorageDrive(drive)),
                r => r.AttributeName == "SCSI Grown Defect List");
        }
    }

    [Fact]
    public void S03_MissingInvalidAndOverflowingScsiBucketsNeverWrap()
    {
        var partial = Scsi(new { read = new { gigabytes_processed = "broken" } });
        Assert.Null(partial.MediaErrors);
        Assert.Null(partial.TotalBytesRead);
        Assert.DoesNotContain(partial.SmartAttributes, a => a.Id is >= 0x84 and <= 0x86);
        foreach (var invalid in new[] { Scsi(new { read = Bucket(-1) }), Scsi(new { }, -1),
            Scsi(new { write = Bucket("oops") }), Scsi(new { verify = "bad" }) })
        {
            Assert.True(invalid.HasUnverifiedCounters);
            Assert.Null(invalid.MediaErrors);
            Assert.Null(invalid.ReallocatedSectors);
            Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(invalid).IsBlocked(true));
        }
        var huge = Scsi(new { read = Bucket(long.MaxValue), verify = Bucket(1) });
        Assert.Equal(HealthState.Critical, huge.HealthState);
        Assert.True(huge.HasUnverifiedCounters);
    }

    private static StorageDriveInfo Ata(string model, int id, long n, string? text = null) => Parse(new
    {
        device = new { protocol = "ATA" }, model_name = model, rotation_rate = 7200, smart_status = new { passed = true },
        ata_smart_attributes = new { table = new[] { new { id, name = "Synthetic", value = 100, raw = new { value = n, @string = text ?? n.ToString() } } } }
    });

    [Fact]
    public void S04_PackedAtaCountersRemainUnverified()
    {
        foreach (string model in new[] { "ST1000DM010", "HGST HTS725050", "TOSHIBA HD" })
        foreach (int id in new[] { 5, 197, 198, 187 })
        foreach (long n in new[] { 1L<<32, (1L<<32)+1, 98784641034L, -1L, long.MinValue })
        {
            var d = Ata(model, id, n);
            Assert.Equal(n, Assert.Single(d.SmartAttributes).RawValue);
            Assert.True(d.HasUnverifiedCounters);
            Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(d).IsBlocked(true));
        }
    }

    private static SmartAttribute Attr(int id, long raw, int current = 95) =>
        new(id, "Synthetic", current, current, 0, raw, raw.ToString(), HealthState.Healthy);

    [Fact]
    public void S05_UnitCalibrationRequiresKnownSchemaAndFitsInt64()
    {
        foreach (var (vendor, unit) in new (CrystalDiskSsdVendor,long)[]
        {
            (CrystalDiskSsdVendor.Samsung,512), (CrystalDiskSsdVendor.Intel,1<<25),
            (CrystalDiskSsdVendor.Kioxia,1<<25), (CrystalDiskSsdVendor.SiliconMotion,1<<25),
            (CrystalDiskSsdVendor.Kingston,1<<30), (CrystalDiskSsdVendor.Wdc,1<<30), (CrystalDiskSsdVendor.Phison,1<<30)
        })
        {
            var (w,r) = CrystalDiskInfoSmartEvaluator.ExtractVendorCalibratedHostDataBytes(vendor, [Attr(241,2),Attr(242,3)]);
            Assert.Equal(unit * 2, w);
            Assert.Equal(unit * 3, r);
            Assert.Null(CrystalDiskInfoSmartEvaluator.ExtractVendorCalibratedHostDataBytes(vendor,[Attr(241,long.MaxValue)]).BytesWritten);
        }
        foreach (int id in new[] { 0xE1,0xEB })
            Assert.Equal(1L<<26, CrystalDiskInfoSmartEvaluator.ExtractVendorCalibratedHostDataBytes(CrystalDiskSsdVendor.Intel,[Attr(id,2)]).BytesWritten);
        Assert.Null(CrystalDiskInfoSmartEvaluator.ExtractVendorCalibratedHostDataBytes(CrystalDiskSsdVendor.Unknown,[Attr(241,4)]).BytesWritten);
    }

    [Fact]
    public void S06_SsdWearAndMechanicalDiskStaySeparate()
    {
        static double? Life(CrystalDiskSsdVendor vendor, string model, SmartAttribute a) =>
            CrystalDiskInfoSmartEvaluator.ExtractVendorCalibratedLifePercent(vendor,model,[a],null);
        Assert.Equal(88, Life(CrystalDiskSsdVendor.SanDisk,"SDSSDP",Attr(0xE6,1200)));
        Assert.Equal(85, Life(CrystalDiskSsdVendor.Wdc,"WD",Attr(0xE6,15<<8)));
        Assert.Equal(98, Life(CrystalDiskSsdVendor.SandForce,"SF",Attr(0xE7,0,98)));
        Assert.Equal(95, Life(CrystalDiskSsdVendor.Micron,"Crucial",Attr(0xCA,0)));
        Assert.Equal(95, Life(CrystalDiskSsdVendor.Samsung,"Samsung 850",Attr(0xB1,0)));
        var hdd = CrystalDiskInfoSmartEvaluator.EnrichDrive(Disk() with { HealthRemainingPercent = 100, WearLevelUsedPercent = 0 });
        Assert.Null(hdd.HealthRemainingPercent);
        Assert.Null(hdd.WearLevelUsedPercent);
    }

    [Fact]
    public void S07_HoursRejectCorruptValuesAndApplyVendorUnitsOnce()
    {
        Assert.Equal(8500, Ata("Synthetic",9,1L<<44,"8500 (12 34 0)").PowerOnHours);
        Assert.Equal(100, Ata("HITACHI_DK",9,6000).PowerOnHours);
        Assert.Equal(100, Ata("MAXTOR X",9,6000).PowerOnHours);
        Assert.Equal(200, Ata("FUJITSU",9,720000).PowerOnHours);
        Assert.Null(Ata("Synthetic",9,(1L<<44)+2).PowerOnHours);
        Assert.Null(Ata("Synthetic",9,-16777215).PowerOnHours);
    }

    [Fact]
    public void S08_NativeAndJsonNvmeUseSameCriticalLimits()
    {
        foreach (var (flag, errors, spare, used) in new (int,long,int,int)[]
        {
            (1,0,100,0),(2,0,100,0),(4,0,100,0),(8,0,100,0),(16,0,100,0),
            (0,1,100,0),(0,1L<<32,100,0),(0,0,10,0),(0,0,9,0),(0,0,100,90),
            (0,0,100,100),(0,0,100,255),(0,0,100,0),(0,0,100,75)
        })
        {
            var log = new byte[512];
            log[0]=(byte)flag;
            log[3]=(byte)spare;
            log[4]=10;
            log[5]=(byte)used;
            BinaryPrimitives.WriteInt64LittleEndian(log.AsSpan(160),errors);
            var native = NvmeSmartLogParser.BuildDriveInfo(0,NvmeSmartLogParser.ParseSmartLog(log)!);
            var json = Parse(new { device = new { protocol="NVMe" }, smart_status = new { passed=true },
                nvme_smart_health_information_log = new { critical_warning=flag, available_spare=spare,
                    available_spare_threshold=10, percentage_used=used, media_errors=errors } });
            foreach (var d in new[] { native, json })
            {
                Assert.Equal(errors,d.MediaErrors);
                Assert.False(d.HasUnverifiedCounters);
                if (flag > 0 || errors > 0 || spare <= 10 || used >= 90)
                {
                    Assert.Equal(HealthState.Critical,d.HealthState);
                    Assert.Equal(70,Score(d));
                    Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(d).IsHardBlockedCritical);
                }
                else Assert.Equal(used == 75 ? HealthState.Warning : HealthState.Healthy,d.HealthState);
            }
        }
        var high = new byte[512];
        high[168]=1;
        var highBinary=NvmeSmartLogParser.BuildDriveInfo(0,NvmeSmartLogParser.ParseSmartLog(high)!);
        var highJson=Parse(new { nvme_smart_health_information_log=new { media_errors="18446744073709551616" } });
        foreach (var d in new[] { highBinary, highJson })
        {
            Assert.Equal(long.MaxValue,d.MediaErrors);
            Assert.True(d.HasUnverifiedCounters);
            Assert.Contains("saturated",d.HealthSummary);
            Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(d).IsHardBlockedCritical);
        }
        var corrupt=Parse(new { nvme_smart_health_information_log=new { media_errors=-1 } });
        Assert.Null(corrupt.MediaErrors);
        Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(corrupt).IsBlocked(true));
    }

    [Fact]
    public void S09_NvmeKelvinIdentifyAndPciIds()
    {
        Assert.Null(NvmeSmartLogParser.ParseSmartLog(new byte[512]));
        Assert.Null(NvmeSmartLogParser.ParseIdentifyController(new byte[4096]));
        foreach (var (k,c) in new (ushort,double?)[] { (0,null),(232,null),(234,-39),(311,38),(473,200),(65535,null) })
        {
            var log = new byte[512];
            log[3]=100;
            BinaryPrimitives.WriteUInt16LittleEndian(log.AsSpan(1),k);
            BinaryPrimitives.WriteUInt16LittleEndian(log.AsSpan(200),k);
            var parsed=NvmeSmartLogParser.ParseSmartLog(log)!;
            Assert.Equal(c,parsed.CompositeTemperatureC);
            Assert.Equal(c.HasValue ? 1 : 0,parsed.AdditionalTemperaturesC.Count);
        }
        var id = new byte[4096];
        id[82]=1; id[81]=4; id[80]=2; id[520]=4; id[525]=1; id[266]=1;
        var info = NvmeSmartLogParser.ParseIdentifyController(id)!;
        Assert.Equal("NVM Express 1.4.2",info.StandardVersion);
        Assert.True(info.SupportsTrim && info.SupportsVolatileWriteCache && info.HasTemperatureThresholds);
        Assert.Equal((9u,10u,11u,12u),CrystalDiskStorageProbeService.GetPcieDevPropKeyPids());
    }

    private static StorageDriveInfo Disk(int i = 0) => new()
    {
        DiskIndex=i, DeviceId=$@"\\.\PhysicalDrive{i}", Model="Synthetic", SerialNumber=$"SERIAL-{i}",
        InterfaceBus="SATA", MediaKind=StorageMediaKind.Hdd, DriveLetters=[i==0 ? "X:" : "Y:"],
        CapacityBytes=1000204886016, HealthState=HealthState.Healthy, IdentityState=ReadingState.Verified,
        SmartOverallPassed=true, TemperatureC=39
    };

    [Fact]
    public void S10_NvmeSourceDisagreementsRemainAttributed()
    {
        var a = Disk() with { MediaKind=StorageMediaKind.NvmeSsd, SmartSource="Smartmontools (smartctl)", MediaErrors=0 };
        var b = a with { SmartSource="Native NVMe" };
        foreach (var changed in new[] { b with { TemperatureC=58 }, b with { MediaErrors=3 },
            b with { SerialNumber="OTHER" }, b with { CapacityBytes=1024 } })
        {
            var d = SmartCtlDiagnosticsService.ReconcileNvme(a,changed);
            Assert.Equal(ReadingState.Conflict,d.IdentityState);
            Assert.Equal(39,d.SourceObservations[0].TemperatureC);
            Assert.Equal(changed.TemperatureC,d.SourceObservations[1].TemperatureC);
            Assert.Equal(changed.MediaErrors,d.SourceObservations[1].MediaErrors);
            Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(d).IsBlocked(true));
        }
        foreach (var state in new[] { ReadingState.Unavailable, ReadingState.AccessDenied })
            Assert.Equal(state,SmartCtlDiagnosticsService.ReconcileNvme(a,b with { IdentityState=state }).IdentityState);
        Assert.Equal(ReadingState.Verified,SmartCtlDiagnosticsService.ReconcileNvme(a,b).IdentityState);
    }

    [Fact]
    public void S11_StandbyCannotGenerateAlertsOrBenchmarkApproval()
    {
        foreach (var smart in new[] { Array.Empty<StorageDriveInfo>(), new[] { Disk(1) } })
        {
            var rows=SmartCtlDiagnosticsService.MergeSmartWithWindowsDrives(smart,[Disk(),Disk(1)],true);
            var d=Assert.Single(rows,x=>x.DiskIndex==0);
            Assert.Equal(ReadingState.Standby,d.IdentityState);
            Assert.Equal(HealthState.Unknown,d.HealthState);
            Assert.True(DriveBenchmarkSafetyPolicy.Evaluate("X:",rows).IsBlocked(true));
            Assert.True(DriveBenchmarkSafetyPolicy.EvaluateByPhysicalDiskNumbers("test",[0],rows).IsBlocked(true));
            Assert.Empty(DriveIdentityResolver.HistoryCandidates([d]));
            var snapshot = new HardwareSnapshot { StorageDrives=[d] };
            Assert.Null(new HistorySampler().Create(snapshot).MaxStorageTempC);
            Assert.NotEqual(HealthState.Healthy, HealthScoreCalculator.Evaluate(snapshot).StorageState);
            Assert.Empty(new AlertEvaluator().Evaluate(snapshot,[new AlertRule { Metric=AlertMetricType.StorageTemperatureC,
                WarningThreshold=30,CriticalThreshold=35 }]));
        }
    }

    [Fact]
    public void S12_UsbLossInvalidatesEvenReturningSensors()
    {
        var a=Disk() with { InterfaceBus="USB", SmartTemperature=new("disk","temp","test",null,DateTime.UtcNow,"C","test",39,ReadingState.Verified) };
        foreach (var probes in new List<MonitorService.StorageSample>[] { [], [new(1,"OTHER","Other",31)], [new(0,"OTHER","Other",47)] })
        {
            var rows=MonitorService.MergeStorageWithLiveSensors([a],probes);
            var d=Assert.Single(MonitorService.MergeStorageWithLiveSensors(rows,[new(0,a.SerialNumber,a.Model,30)]));
            Assert.Equal(ReadingState.Stale,d.SmartTemperature!.State);
            Assert.Null(d.TemperatureC);
            Assert.Empty(d.DriveLetters);
            Assert.Empty(DriveIdentityResolver.HistoryCandidates([d]));
            Assert.True(DriveBenchmarkSafetyPolicy.EvaluateDrive(d).IsBlocked(true));
        }
    }

    [Fact]
    public void S13_ChsRoundingAcceptsOnlyCorroboratedGeometry()
    {
        var a=Disk();
        var bytes=a.CapacityBytes!.Value;
        Assert.Equal(ReadingState.Verified,Assert.Single(PhysicalDiskMatcher.Resolve([a],[a with { CapacityBytes=1000202273280 }])).State);
        Assert.Equal(ReadingState.Conflict,Assert.Single(PhysicalDiskMatcher.Resolve([a],[a with { CapacityBytes=bytes-bytes%(255L*63*4096) }])).State);
        Assert.Null(Assert.Single(PhysicalDiskMatcher.Resolve([a],[a with { CapacityBytes=bytes-1048577 }])).Disk);
    }

    private static BatteryMetrics Battery(bool ac, double? charge=null, double? discharge=null,
        double? design=null, double? full=null, bool ups=false) =>
        MonitorService.CalculateBattery(new Win32NativeApi.SystemPowerStatus
        {
            ACLineStatus=(byte)(ac?1:0), BatteryFlag=0, BatteryLifePercent=100, BatteryLifeTime=-1
        },new WmiCachedMetadata { HasExternalUps=ups }, () => (null,36400,charge,discharge,charge>0,discharge>0),
        lhmDesignMwh:design, lhmFullMwh:full);

    private static PowerMetrics Power(double? cpu=65, GpuMetrics[]? gpus=null, BatteryMetrics? battery=null,
        bool estimate=true, double? psu=null, List<PowerRailReading>? rails=null) =>
        MonitorService.BuildPowerMetrics(new CpuMetrics { PackagePowerWatts=cpu },gpus??[],null,psu,
            battery??new BatteryMetrics(),new RamMetrics(),[],rails??[],
            new AppSettings { EnableEstimatedPowerFallback=estimate },"Synthetic plan");

    [Fact]
    public void S14_DesktopSkipsBatteryProvider()
    {
        var b=MonitorService.CalculateBattery(new Win32NativeApi.SystemPowerStatus
            { BatteryFlag=128, ACLineStatus=1 },new WmiCachedMetadata(),()=>throw new InvalidOperationException());
        Assert.False(b.HasBattery);
        Assert.False(b.IsUpsDevice);
        Assert.Equal(PowerBackupSourceKind.None,b.PowerBackupKind);
        Assert.Equal("AC Power (Desktop)",b.StatusText);
        Assert.Null(b.WearLevelPercent);
        Assert.Equal(HealthState.Unknown,b.HealthState);
        Assert.Null(Power(battery:b).WallPowerWatts);
    }

    [Fact]
    public void S15_ChargeIsNotWallPowerAndConflictsCannotPredictRuntime()
    {
        var charging=Battery(true,charge:42.5);
        Assert.Equal("Charging",charging.StatusText);
        Assert.Equal(42.5,Power(battery:charging).BatteryChargeWatts);
        Assert.Null(Power(battery:charging).WallPowerWatts);
        Assert.Null(charging.WearLevelPercent);
        var dc=Battery(false,discharge:18.2);
        Assert.Equal("Discharging",dc.StatusText);
        Assert.Equal(TimeSpan.FromHours(2),dc.EstimatedRuntimeRemaining);
        Assert.Equal(18.2,Power(battery:dc).WallPowerWatts);
        Assert.Null(Power(battery:dc).AcInputWatts);
        Assert.Equal("Fully Charged (AC)",Battery(true,0,0).StatusText);
        var bad=Battery(false,20,30);
        Assert.Null(bad.EstimatedRuntimeRemaining);
        Assert.Null(Power(battery:bad).WallPowerWatts);
    }

    [Fact]
    public void S16_UpsAndWearBoundaries()
    {
        var ups=Battery(true,ups:true);
        Assert.True(ups.IsUpsDevice);
        Assert.Equal(PowerBackupSourceKind.ExternalUps,ups.PowerBackupKind);
        foreach (var wear in new[] { -1,0,34.9,35,54.9,55,100 })
        {
            var b=Battery(true,design:10000,full:10000-100*wear);
            Assert.Equal(Math.Max(0,wear),b.WearLevelPercent);
            Assert.Equal(wear>=55 ? HealthState.Critical : wear>=35 ? HealthState.Warning : HealthState.Healthy,b.HealthState);
        }
        Assert.Null(Battery(true,design:0,full:200).WearLevelPercent);
    }

    [Fact]
    public void S17_RailsAndIntegratedPowerAreNotCountedTwice()
    {
        var rail=new PowerRailReading("CPU","Package",45,DataProvenance.Measured,"test");
        var p=Power(45,[new() { IsIntegrated=true,PowerWatts=12 },new() { PowerWatts=110 }],rails:[rail,rail]);
        Assert.Single(p.Rails,r=>r.Component=="CPU");
        Assert.Equal(155,p.MeasuredComponentSumWatts);
        Assert.Equal(122,p.GpuTotalWatts);
        Assert.Contains("iGPU excluded",p.MeasuredComponentSummary);
        double? sum=null;
        List<PowerRailReading> rails=[];
        MonitorService.AddMeasuredRail(rails,rail,ref sum);
        MonitorService.AddMeasuredRail(rails,rail with { SensorName="PACKAGE " },ref sum);
        MonitorService.AddMeasuredRail(rails,rail with { SensorName="Core 1",IsSubRail=true },ref sum);
        Assert.Equal(45,sum);
        Assert.Equal(2,rails.Count);
    }

    [Fact]
    public void S18_AmbiguousGpusAreExcludedEvenWhenOneSensorIsSleeping()
    {
        var gpu=new GpuMetrics { AdapterLuid=101,PowerWatts=40 };
        foreach (var gpus in new GpuMetrics[][] { [gpu,gpu], [gpu,gpu with { PowerWatts=null }],
            [gpu with { PowerDomainUnresolved=true }], [new(){PowerWatts=40},new(){PowerWatts=40}] })
        {
            var p=Power(45,gpus,estimate:false);
            Assert.Equal(45,p.MeasuredComponentSumWatts);
            Assert.True(p.IsEstimateIncomplete);
        }
        var partial=Power(null,[new() { PowerWatts=90 }]);
        Assert.Null(partial.EstimatedSystemWatts);
        Assert.True(partial.IsEstimateIncomplete);
    }

    [Fact]
    public void S19_WallInputBatteryDcAndComponentEstimatesStaySeparate()
    {
        var estimated=Power();
        Assert.Null(estimated.WallPowerWatts);
        Assert.True(estimated.EstimatedSystemWatts>65);
        Assert.Equal(DataProvenance.Estimated,estimated.SystemTotalProvenance);
        Assert.Contains("not wall AC",estimated.EstimationMethodology);
        var off=Power(estimate:false);
        Assert.Null(off.EstimatedSystemWatts);
        Assert.Equal(65,off.MeasuredComponentSumWatts);
        var input=Power(psu:210);
        Assert.Equal(210,input.AcInputWatts);
        Assert.Null(input.EstimatedSystemWatts);
        var dc=Power(10,battery:Battery(false,discharge:22));
        Assert.Equal(22,dc.WallPowerWatts);
        Assert.Null(dc.AcInputWatts);
        Assert.Null(dc.EstimatedSystemWatts);
        Assert.Null(Power(double.NaN,psu:double.PositiveInfinity).WallPowerWatts);
    }

    [Fact]
    public void S20_MissingWallInvalidWattsClockStepsAndRateChanges()
    {
        var e=new PowerEnergyIntegrator();
        EnergyIntegrationSnapshot Sample(int seconds,double? wall=100,double tariff=0.1) =>
            e.RecordSample(DateTime.UnixEpoch.AddSeconds(seconds),70,95,wall,10,5,tariff);
        Sample(0);
        Assert.Equal(100*2.0/3600,Sample(2).DeltaWallWh,8);
        Assert.Equal(0,Sample(47).DeltaWallWh);
        Assert.Equal(0,Sample(42).DeltaWallWh);
        Assert.Equal(0,Sample(47).DeltaWallWh);
        foreach (var value in new double?[] { null,double.NaN,double.PositiveInfinity,-10 })
        {
            var s=Sample(49,value);
            Assert.Null(s.EstimatedHourlyCost);
            Assert.Equal(0,s.DeltaWallWh);
        }
        e=new PowerEnergyIntegrator();
        Sample(0,1000);
        Sample(18,1000);
        Assert.Equal(0.0018,Sample(36,1000,0.25).EstimatedSessionCost!.Value,4);
    }

    [Fact]
    public void S21_CrossProtocolHistoryResetAndHeartbeat()
    {
        var d=Disk() with { MediaErrors=10,ReallocatedSectors=1 };
        var a=DriveIdentityResolver.FromStorageDrive(d);
        var b=a with { MediaKind=StorageMediaKind.NvmeSsd,InterfaceBus="NVMe",MediaErrors=0 };
        var cross=DriveIdentityResolver.BuildComparisonTable(a,b);
        Assert.Contains(cross,r=>r.AttributeName.Contains("NVMe Media") && r.PreviousValue=="N/A");
        Assert.Contains(DriveIdentityResolver.BuildComparisonTable(a,a with { MediaErrors=0 }),
            r=>r.DeltaDisplay=="-10" && r.Status==EarlyWarningSeverity.Information);
        Assert.False(DriveIdentityResolver.ShouldRecordSnapshot(a,a with { TemperatureC=41.9 },TimeSpan.FromMinutes(5)));
        Assert.True(DriveIdentityResolver.ShouldRecordSnapshot(a,a with { TemperatureC=42 },TimeSpan.FromMinutes(5)));
        Assert.Empty(DriveIdentityResolver.HistoryCandidates([d,d with { DiskIndex=1 }]));
    }

    [Fact]
    public void S22_StorageAndGpuHistoryDoNotBridgeAmbiguousPolls()
    {
        var chart=new LiveTelemetryRingBuffer(4);
        var sampler=new HistorySampler();
        var a=new GpuMetrics { AdapterLuid=42,AdapterAddress=new(1,0,0),TemperatureC=44 };
        TelemetryHistorySample Push(params GpuMetrics[] cards)
        {
            var s=new HardwareSnapshot { Gpus=cards,StorageDrives=[Disk(),Disk(1) with { TemperatureC=90,IdentityState=ReadingState.Stale }] };
            chart.Push(s);
            return sampler.Create(s);
        }
        Assert.Equal(39,Push(a).MaxStorageTempC);
        Push(a with { AdapterAddress=null });
        Assert.Null(Push(a with { AdapterAddress=new(8,0,0) }).GpuTempC);
        Assert.Null(Push(a,a).GpuTempC);
        Assert.All(chart.GpuTemp,Assert.Null);
    }

    [Fact]
    public async Task S23_ExportsScrubFreeTextAndRespectLocalOptOut()
    {
        const string host = "HOST-SECRET-99", serial = "SN-PRIVATE-9999", orphan = "SN-UNASSIGNED-77";
        const string mac = "AA:BB:CC:DD:EE:FF", path = @"C:\Users\TestSecretUser\AppData\Local\history.db";
        const string uuid = "GPU-12345678-1234-1234-1234-123456789abc";
        const string text = $"host={host} serial={serial} {mac} {path} {uuid}";
        var s = new HardwareSnapshot
        {
            StorageDrives=[Disk() with { SerialNumber=serial,HealthSummary=text+" "+orphan }],
            UnassignedSmartSamples=[Disk(1) with { SerialNumber=orphan }],
            Gpus=[new() { Name="Synthetic", ExternalPowerLimit=new(uuid,"power","test",null,DateTime.UnixEpoch,"W","test",40,ReadingState.Verified) }]
        };
        var inv=new HardwareInventory { ComputerName=host };
        var env=new EnvironmentDiagnosticStatus(false,false,false,null,false,null,path,path,SecurityPostureSummary:text);
        var compatibility=new SystemCompatibilityReport(DateTime.UnixEpoch,"1","Synthetic","64","64",
            default,"Test",default,default,false,false,false,false,null,null,text,
            [new("test",text,default,text,text)],[]);
        var alert=new AlertEvent(1,DateTime.UnixEpoch,"id","name",default,default,"disk",1,2,"C",serial+" "+host,false);
        var exporter=new ReportExportService();
        var file=Path.Combine(Path.GetTempPath(),$"cvx-share-{Guid.NewGuid():N}.txt");
        try
        {
            foreach (bool redact in new[] { true,false })
            {
                foreach (var export in new Func<Task<string>>[]
                {
                    ()=>exporter.ExportSnapshotCsvAsync(file,s,inv,redact),
                    ()=>exporter.ExportHtmlReportAsync(file,s,inv,[],[alert],[new() { DriveModel=serial }],TemperatureUnit.Celsius,redact),
                    ()=>exporter.ExportHardwareDiagnosticsReportAsync(file,s,env,redact),
                    ()=>exporter.ExportCompatibilityReportAsync(file,compatibility,redact)
                })
                {
                    await export();
                    string result=await File.ReadAllTextAsync(file);
                    foreach (string token in new[] { host,serial,mac,"TestSecretUser",uuid })
                        Assert.Equal(!redact,result.Contains(token,StringComparison.OrdinalIgnoreCase));
                    if (redact) Assert.DoesNotContain(orphan,result);
                }
            }
            Assert.Equal(serial,s.StorageDrives[0].SerialNumber);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task S24_ReportsIdentifyEstimatesAndHideUnresolvedHealthyClaims()
    {
        var unresolved=new[] { ReadingState.Standby,ReadingState.Conflict,ReadingState.Ambiguous }
            .Select((state,i)=>Disk(i) with { IdentityState=state, HealthSummary="BAD-CLAIM SMART: Passed" });
        var s=new HardwareSnapshot { Power=Power(), StorageDrives=[..unresolved,Ata("HGST",187,98784641034)] };
        var inv=new HardwareInventory();
        var exporter=new ReportExportService();
        var file=Path.Combine(Path.GetTempPath(),$"cvx-source-{Guid.NewGuid():N}.txt");
        try
        {
            foreach (var export in new Func<Task<string>>[]
            {
                ()=>exporter.ExportSnapshotCsvAsync(file,s,inv),
                ()=>exporter.ExportHtmlReportAsync(file,s,inv,[],[],[],TemperatureUnit.Celsius)
            })
            {
                await export();
                var report=await File.ReadAllTextAsync(file);
                foreach (var label in new[] { "Estimated","not wall AC","Standby","Conflict","Ambiguous","vendor encoding unverified" })
                    Assert.Contains(label,report,StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("BAD-CLAIM",report);
            }
        }
        finally { File.Delete(file); }
    }
}
