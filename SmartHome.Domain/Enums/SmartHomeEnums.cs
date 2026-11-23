namespace SmartHome.Domain.Enums;

public enum UserRole
{
    Admin = 0,
    FamilyMember = 2
}

public enum DeviceCategory
{
    Lighting = 0,
    Outlet = 1,
    Climate = 2,
    Security = 3,
    Appliance = 4,
    Lock = 5
}

public enum DeviceStatus
{
    Off = 0,
    On = 1,
    Unavailable = 2
}

public enum ClimateMode
{
    Off = 0,
    Heat = 1,
    Cool = 2,
    Auto = 3,
    Fan = 4
}

public enum SensorType
{
    Temperature = 0,
    Humidity = 1,
    Luminance = 2,
    Motion = 3,
    DoorContact = 4,
    WindowContact = 5,
    PowerMeter = 6
}

public enum EventSeverity
{
    Info = 0,
    Warning = 1,
    Critical = 2
}

public enum EventType
{
    DeviceStateChanged = 0,
    SecurityAlert = 1,
    SensorThresholdExceeded = 2,
    DeviceUnavailable = 3,
    ScenarioExecuted = 4,
    UserAction = 5,
    SystemBackup = 6,
    SystemError = 7
}

public enum ScenarioTriggerType
{
    Manual = 0,
    Schedule = 1,
    SensorEvent = 2,
    VisualFlow = 3
}
