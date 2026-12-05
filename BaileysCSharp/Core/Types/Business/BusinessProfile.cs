namespace BaileysCSharp.Core.Types.Business
{
    /// <summary>Baileys <c>DayOfWeekBussines</c> wire values.</summary>
    public enum BusinessDayOfWeek
    {
        Sun, Mon, Tue, Wed, Thu, Fri, Sat
    }

    /// <summary>Baileys <c>HoursDay['mode']</c>.</summary>
    public enum BusinessHoursMode
    {
        /// <summary><c>specific_hours</c>: needs <see cref="HoursDay.OpenTimeInMinutes"/> and <see cref="HoursDay.CloseTimeInMinutes"/>.</summary>
        SpecificHours,
        /// <summary><c>open_24h</c>.</summary>
        Open24h,
        /// <summary><c>appointment_only</c>.</summary>
        AppointmentOnly
    }

    /// <summary>Baileys <c>HoursDay</c>.</summary>
    public class HoursDay
    {
        public BusinessDayOfWeek Day { get; set; }
        public BusinessHoursMode Mode { get; set; }

        /// <summary>Opening time in minutes since midnight (only for <see cref="BusinessHoursMode.SpecificHours"/>).</summary>
        public string? OpenTimeInMinutes { get; set; }

        /// <summary>Closing time in minutes since midnight (only for <see cref="BusinessHoursMode.SpecificHours"/>).</summary>
        public string? CloseTimeInMinutes { get; set; }
    }

    /// <summary>Baileys <c>UpdateBussinesProfileProps['hours']</c>.</summary>
    public class BusinessHoursUpdate
    {
        public string Timezone { get; set; } = "";
        public List<HoursDay> Days { get; set; } = new();
    }

    /// <summary>Baileys <c>UpdateBussinesProfileProps</c>: only the fields that are set (not null) are sent.</summary>
    public class UpdateBusinessProfileProps
    {
        public string? Address { get; set; }
        public List<string>? Websites { get; set; }
        public string? Email { get; set; }
        public string? Description { get; set; }
        public BusinessHoursUpdate? Hours { get; set; }
    }

    /// <summary>Baileys <c>WABusinessHoursConfig</c> (the attributes of a <c>business_hours_config</c> node).</summary>
    public class WABusinessHoursConfig
    {
        public string? DayOfWeek { get; set; }
        public string? Mode { get; set; }
        public int? OpenTime { get; set; }
        public int? CloseTime { get; set; }
    }

    /// <summary>Baileys <c>WABusinessProfile['business_hours']</c>.</summary>
    public class WABusinessHours
    {
        public string? Timezone { get; set; }
        public List<WABusinessHoursConfig>? BusinessConfig { get; set; }
    }

    /// <summary>Baileys <c>WABusinessProfile</c>.</summary>
    public class WABusinessProfile
    {
        public string? Wid { get; set; }
        public string? Address { get; set; }
        public string Description { get; set; } = "";
        public List<string> Website { get; set; } = new();
        public string? Email { get; set; }
        public string? Category { get; set; }
        public WABusinessHours BusinessHours { get; set; } = new();
    }
}
