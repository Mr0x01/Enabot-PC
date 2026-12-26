namespace Enabot.Tutk;

internal interface ITutkSettings
{
    string TutkDirectory { get; }
    string TutkLicense { get; }
    string TutkAuthKey { get; }
    string DiagnosticLogPath { get; }
    string TutkRegionCode { get; }
    string NativeLogPath { get; }
    int AvChannel { get; }
    int AvTimeoutSeconds { get; }
    int AvResend { get; }
    int AvBufferBytes { get; }
    int AvSecurityMode { get; }
    int AvAuthType { get; }
    string AvTextEncoding { get; }
    int TutkInitUdpPort { get; }
    int TutkAvMaxChannels { get; }
    string RdtHeartbeatMode { get; }
    int VideoTargetBufferMs { get; }
}

internal interface ITutkDevice
{
    int RobotId { get; }
    string Udid { get; }
    string Account { get; }
    string Password { get; }
}
