namespace Harbor;

public enum HarborError
{
    AppleServiceMissing, NotTrusted, DeviceLocked, Disconnected, Cancelled, DiskFull, Lockdown, BackupFailed,
    NotABackup, IncompleteBackup, PasswordRequired, WrongPassword, NoWhatsApp, Database, Protocol
}

public sealed class HarborException(HarborError error, string detail = "") : Exception(Describe(error, detail))
{
    public HarborError Error { get; } = error;

    private static string Describe(HarborError error, string detail) => error switch
    {
        HarborError.AppleServiceMissing => "iPhone-u tanımaq üçün Apple Devices və ya iTunes proqramı lazımdır. Quraşdırıb bir dəfə açın.",
        HarborError.NotTrusted => "iPhone bu kompüterə etibar etmir. Kilidini açın, \"Etibar et\" seçin və yenidən cəhd edin. Sual çıxmırsa, Apple Devices və ya iTunes proqramını bir dəfə açın.",
        HarborError.DeviceLocked => "iPhone kilidlidir. Kilidini açın, kodu daxil edin və yenidən cəhd edin.",
        HarborError.Disconnected => "iPhone ilə əlaqə kəsildi. Kabeli yoxlayıb yenidən cəhd edin.",
        HarborError.Cancelled => "Əməliyyat dayandırıldı.",
        HarborError.DiskFull => "Kompüterdə kifayət qədər boş yer yoxdur.",
        HarborError.Lockdown => $"iPhone sorğunu qəbul etmədi ({detail}).",
        HarborError.BackupFailed => $"iPhone backup-ı tamamlamadı.\n{detail}",
        HarborError.NotABackup => "Bu qovluqda iPhone backup-ı tapılmadı. İçində Manifest.db olan qovluğu seçin.",
        HarborError.IncompleteBackup => "Bu backup yarımçıqdır. Yenidən backup alın.",
        HarborError.PasswordRequired => "Backup şifrəlidir. Backup parolunu daxil edin.",
        HarborError.WrongPassword => "Backup parolu yanlışdır.",
        HarborError.NoWhatsApp => "Bu backup-da WhatsApp və ya WhatsApp Business söhbətləri tapılmadı.",
        HarborError.Database => $"Söhbət bazası oxunmadı: {detail}",
        _ => $"iPhone gözlənilməz cavab verdi: {detail}",
    };
}
