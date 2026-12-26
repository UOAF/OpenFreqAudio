namespace OpenFreqAudio;

/// <summary>
/// Preset configuration for different types of radio stations with realistic parameters
/// Platform altitude (MSL) is handled separately.
/// </summary>
public class RadioStationPreset
{
    public string? Name { get; set; }
    public string? Category { get; set; }
    public double AntennaElevation_m { get; set; }

    /// <summary>The transmitter's carrier power, for both bands</summary>
    public double TxPower_W { get; set; }

    /// <summary>
    /// The receiver's noise figure (NF), at its input connector, for both bands.
    /// <see cref="ExternalNoise"/> adds the feeder and the external noise to get the noise floor.
    /// The values are typical engineering values, because few datasheets give an NF.
    /// A datasheet sensitivity is not a noise floor. For AM it is about 18 dB above the floor.
    /// </summary>
    public double NoiseFigure_dB { get; set; }

    // Frequency stability (parts per million)
    public double MinPpm { get; set; }
    public double MaxPpm { get; set; }
    
    public double GetRandomPpm() => MinPpm + Random.Shared.NextDouble() * (MaxPpm - MinPpm);

    public string? Description { get; set; }
    
    public AmbientNoiseType AmbientNoiseType { get; set; }
    
    
    
    public RadioStationPreset()
    { }

    public RadioStationPreset(string name, string category, double antennaElevation,
        double txPower, double noiseFigure,
        double minPpm, double maxPpm,
        AmbientNoiseType ambientNoiseType,
        string description)
    {
        Name = name;
        Category = category;
        AntennaElevation_m = antennaElevation;
        TxPower_W = txPower;
        NoiseFigure_dB = noiseFigure;
        MinPpm = minPpm;
        MaxPpm = maxPpm;
        AmbientNoiseType = ambientNoiseType;
        Description = description;
    }
    
    public override bool Equals(object? obj)
    {
        return obj is RadioStationPreset other && Name == other.Name;
    }

    public override int GetHashCode() => Name?.GetHashCode() ?? 0;
}

public static class RadioStationPresets
{
    // ================================================================
    // AIRBORNE PLATFORMS
    // ================================================================

    public static readonly RadioStationPreset AWACS = new(
        name: "AWACS",
        category: "Airborne",
        antennaElevation: 3.0,
        // Airborne UHF AM radios give 10-15 W
        // AWACS gets its range from its height: at 10 W,
        // two aircraft at altitude reach the radio horizon with about 20 dB C/N.
        txPower: 10.0,
        noiseFigure: 10.0, // All aircraft: no data separates the aircraft types
        minPpm: 0.1, // Exceptional stability - military OCXO
        maxPpm: 0.5,
        ambientNoiseType: AmbientNoiseType.Stationary, // We dont want the engine whine there, stationary sounds better for that case
        description: "E-3 Sentry / E-2 Hawkeye - Airborne Early Warning & Control"
    );

    public static readonly RadioStationPreset FighterF16 = new(
        name: "F-16 Fighting Falcon",
        category: "Airborne",
        antennaElevation: 2.0,
        txPower: 10.0, // AN/ARC-210: 10 W AM
        noiseFigure: 10.0,
        minPpm: 0.1, // Modern OCXO in AN/ARC-210
        maxPpm: 0.5,
        ambientNoiseType: AmbientNoiseType.AirF16,
        description: "F-16C/D with AN/ARC-210 multiband radio"
    );

    public static readonly RadioStationPreset FighterF15 = new(
        name: "F-15 Eagle",
        category: "Airborne",
        antennaElevation: 2.5,
        txPower: 10.0, // AN/ARC-186 (VHF) and AN/ARC-164 (UHF): 10 W AM
        noiseFigure: 10.0,
        minPpm: 0.5, // Crystal oscillator in ARC-164, less stable than ARC-210 OCXO
        maxPpm: 2.0,
        ambientNoiseType: AmbientNoiseType.AirF15,
        description: "F-15C/D/E with AN/ARC-164 UHF and AN/ARC-186 VHF radios"
    );

    public static readonly RadioStationPreset FighterGeneric = new(
        name: "Fighter Aircraft",
        category: "Airborne",
        antennaElevation: 2.0,
        txPower: 10.0,
        noiseFigure: 10.0,
        minPpm: 0.5,
        maxPpm: 2.0,
        ambientNoiseType: AmbientNoiseType.AirGeneric,
        description: "Generic tactical fighter with standard military radios"
    );

    public static readonly RadioStationPreset Tanker = new(
        name: "Tanker Aircraft",
        category: "Airborne",
        antennaElevation: 2.5,
        txPower: 10.0,
        noiseFigure: 10.0,
        minPpm: 0.5, // Good quality TCXO
        maxPpm: 2.0,
        ambientNoiseType: AmbientNoiseType.AirGeneric,
        description: "KC-135/KC-10 aerial refueling aircraft"
    );

    public static readonly RadioStationPreset Transport = new(
        name: "Transport Aircraft",
        category: "Airborne",
        antennaElevation: 2.5,
        txPower: 10.0,
        noiseFigure: 10.0,
        minPpm: 0.5, // Standard military TCXO
        maxPpm: 2.0,
        ambientNoiseType: AmbientNoiseType.AirGeneric,
        description: "C-130/C-17 military transport aircraft"
    );

    public static readonly RadioStationPreset Helicopter = new(
        name: "Helicopter",
        category: "Airborne",
        antennaElevation: 1.5,
        txPower: 10.0,
        noiseFigure: 10.0,
        minPpm: 1.0, // More vibration, temperature variation
        maxPpm: 3.0,
        ambientNoiseType: AmbientNoiseType.AirGeneric,
        description: "AH-64/UH-60 attack and utility helicopters"
    );

    // ================================================================
    // GROUND MILITARY
    // ================================================================

    public static readonly RadioStationPreset GCI_LowTower = new(
        name: "GCI Station (Low Tower)",
        category: "Ground Military",
        antennaElevation: 50.0,
        txPower: 100.0, // Assumes an external amplifier. A ground-to-air set (GRC-171) gives about 20 W.
        noiseFigure: 5.0, // A fixed site can use a low-noise preamplifier
        minPpm: 0.5, // Fixed installation, climate controlled
        maxPpm: 2.0,
        ambientNoiseType: AmbientNoiseType.Stationary,
        description: "Ground Control Intercept - 50m tower"
    );

    public static readonly RadioStationPreset GCI_HighTower = new(
        name: "GCI Station (High Tower)",
        category: "Ground Military",
        antennaElevation: 100.0,
        txPower: 100.0,
        noiseFigure: 5.0,
        minPpm: 0.1, // Best ground infrastructure, OCXO
        maxPpm: 0.5,
        ambientNoiseType: AmbientNoiseType.Stationary,
        description: "Ground Control Intercept - 100m tower"
    );

    public static readonly RadioStationPreset FACC_Standard = new(
        name: "FACC",
        category: "Ground Military",
        antennaElevation: 10.0,
        txPower: 30.0, // Medium power
        noiseFigure: 7.0, // An estimate, between a fixed site and a manpack
        minPpm: 1.0, // Field-deployable, less stable than fixed
        maxPpm: 4.0,
        ambientNoiseType: AmbientNoiseType.Stationary,
        description: "Forward Air Control Center - Standard mast"
    );

    public static readonly RadioStationPreset FACC_Extended = new(
        name: "FACC (Extended Mast)",
        category: "Ground Military",
        antennaElevation: 20.0,
        txPower: 30.0,
        noiseFigure: 7.0,
        minPpm: 0.5, // Better equipment for extended ops
        maxPpm: 2.0,
        ambientNoiseType: AmbientNoiseType.Stationary,
        description: "Forward Air Control Center - Extended telescoping mast"
    );

    public static readonly RadioStationPreset GroundFAC = new(
        name: "Ground FAC",
        category: "Ground Military",
        antennaElevation: 2.0,
        txPower: 5.0, // Handheld low power
        noiseFigure: 8.0, // An estimate for manpack and vehicle radios
        minPpm: 2.0, // Handheld, temperature extremes, battery variation
        maxPpm: 10.0,
        ambientNoiseType: AmbientNoiseType.Ground, // Make it a bit more messy
        description: "Forward Air Controller with handheld radio"
    );

    public static readonly RadioStationPreset JTAC = new(
        name: "JTAC",
        category: "Ground Military",
        // AN/PRC-117F
        antennaElevation: 2.0, // Worn on the back, with the antenna just above the head
        txPower: 10.0, // The highest AM carrier power, 1-10W
        // From the AM sensitivity: -110 dBm for 10 dB SINAD at 70% modulation
        // 11 dB above the floor (18 dB is for 30%)
        noiseFigure: 14.0,
        minPpm: 0.0, // Frequency stability: 1 x 10^-6
        maxPpm: 1.0,
        ambientNoiseType: AmbientNoiseType.Handset, // On foot. OpenFreq mixes in the real sound from OpenSpot.
        description: "Joint Terminal Attack Controller with AN/PRC-117F manpack radio"
    );

    public static readonly RadioStationPreset TacticalVehicle = new(
        name: "Tactical Vehicle",
        category: "Ground Military",
        antennaElevation: 3.5,
        txPower: 20.0, // Vehicle-mounted medium power
        noiseFigure: 8.0,
        minPpm: 1.0, // Vehicle-mounted, some vibration
        maxPpm: 5.0,
        ambientNoiseType: AmbientNoiseType.Ground,
        description: "Military vehicle with mounted tactical radio"
    );

    // ================================================================
    // CIVILIAN
    // ================================================================

    public static readonly RadioStationPreset ATC_Small = new(
        name: "ATC Tower (Small)",
        category: "Civilian",
        antennaElevation: 30.0,
        txPower: 25.0, // Standard civilian VHF
        noiseFigure: 6.0, // A modern fixed civil ground receiver
        minPpm: 2.0, // Budget equipment, standard TCXO
        maxPpm: 5.0,
        ambientNoiseType: AmbientNoiseType.Stationary,
        description: "Small airport control tower"
    );

    public static readonly RadioStationPreset ATC_Major = new(
        name: "ATC Tower (Major)",
        category: "Civilian",
        antennaElevation: 100.0,
        txPower: 25.0,
        noiseFigure: 6.0,
        minPpm: 1.0, // Well-maintained, quality equipment
        maxPpm: 3.0,
        ambientNoiseType: AmbientNoiseType.Stationary,
        description: "Major international airport control tower"
    );

    public static readonly RadioStationPreset UNICOM = new(
        name: "UNICOM",
        category: "Civilian",
        antennaElevation: 15.0,
        txPower: 10.0, // Low power
        noiseFigure: 10.0, // An estimate for basic equipment
        minPpm: 5.0, // Basic/older equipment, minimal maintenance
        maxPpm: 15.0,
        ambientNoiseType: AmbientNoiseType.Stationary,
        description: "Uncontrolled airport common traffic advisory frequency"
    );

    public static readonly RadioStationPreset FlightService = new(
        name: "Flight Service Station",
        category: "Civilian",
        antennaElevation: 40.0,
        txPower: 50.0,
        noiseFigure: 6.0,
        minPpm: 1.0, // Professional service, maintained equipment
        maxPpm: 4.0,
        ambientNoiseType: AmbientNoiseType.Stationary,
        description: "FSS providing weather briefings and flight plan services"
    );

    // ================================================================
    // UTILITY METHODS
    // ================================================================

    // For UI bindings
    public static readonly IEnumerable<RadioStationPreset> AllPresets =
    [
        // Airborne
        AWACS, FighterF16, FighterF15, FighterGeneric, Tanker, Transport, Helicopter,
        // Ground Military
        GCI_LowTower, GCI_HighTower,
        FACC_Standard, FACC_Extended,
        GroundFAC, JTAC, TacticalVehicle,
        // Civilian
        ATC_Small, ATC_Major, UNICOM, FlightService
    ];
    
    /// <summary>The preset with this name, or null if no preset has it</summary>
    public static RadioStationPreset? FindByName(string? name) =>
        AllPresets.FirstOrDefault(p => p.Name == name);

    public static RadioStationPreset GetPresetByBmsAircraftNctr(string? aircraftNctr)
    {
        return aircraftNctr switch
        {
            "F16" => RadioStationPresets.FighterF16,
            "F15" => RadioStationPresets.FighterF15,
            _ => RadioStationPresets.FighterGeneric
        };
    }
}
