using System.Runtime.Versioning;
using System.Security.Principal;

namespace Relay;

// Only the signed-in user, only on interactive logon. No password is stored.
[SupportedOSPlatform("windows")]
internal sealed class ElevatedStart(string executable)
{
    private const string Source = "ZoorDrack.StarCitizenTelemetry.Relay";
    private const int InteractiveToken = 3, Highest = 1, LogonTrigger = 9, Execute = 0;
    private const int Create = 2, Update = 4;

    internal enum State { Missing, Active, NeedsUpdate }

    public static bool IsAdministrator
    {
        get
        {
            using var user = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    internal static string CurrentSid()
    {
        using var user = WindowsIdentity.GetCurrent();
        return user.User!.Value;
    }

    private static string Name(string sid) => $"Relay (Star Citizen) - {sid}";

    internal static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ??
            throw new InvalidOperationException("Планировщик заданий Windows недоступен.");
        dynamic scheduler = Activator.CreateInstance(type)!;
        scheduler.Connect();
        return scheduler;
    }

    // Building a definition has no effect until the user confirms registration.
    internal object Definition(object scheduler, string sid)
    {
        dynamic task = ((dynamic)scheduler).NewTask(0);
        task.RegistrationInfo.Source = Source;
        task.RegistrationInfo.Description = "Запуск Relay при входе пользователя в Windows с доступом к датчикам ПК.";
        task.Principal.UserId = sid;
        task.Principal.LogonType = InteractiveToken;
        task.Principal.RunLevel = Highest;
        task.Settings.DisallowStartIfOnBatteries = false;
        task.Settings.StopIfGoingOnBatteries = false;
        task.Settings.ExecutionTimeLimit = "PT0S";
        task.Settings.MultipleInstances = 2; // IgnoreNew
        dynamic trigger = task.Triggers.Create(LogonTrigger);
        trigger.UserId = sid;
        trigger.Enabled = true;
        dynamic action = task.Actions.Create(Execute);
        action.Path = executable;
        action.WorkingDirectory = Path.GetDirectoryName(executable)!;
        return task;
    }

    private static dynamic? Find(object folder, string sid)
    {
        dynamic registered;
        try { registered = ((dynamic)folder).GetTask(Name(sid)); }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002)) { return null; }
        if ((string?)registered.Definition.RegistrationInfo.Source != Source)
            throw new InvalidOperationException("Это имя уже занято другим заданием Windows.");
        return registered;
    }

    public State Read()
    {
        object folder = Connect().GetFolder(@"\");
        dynamic? registered = Find(folder, CurrentSid());
        if (registered is null) return State.Missing;
        return registered.Enabled && Matches((object)registered.Definition) ? State.Active : State.NeedsUpdate;
    }

    internal bool Matches(object definition)
    {
        dynamic task = definition;
        var sid = CurrentSid();
        return task.Principal.RunLevel == Highest && task.Principal.LogonType == InteractiveToken &&
            SameUser((string?)task.Principal.UserId, sid) &&
            task.Triggers.Count == 1 && task.Triggers[1].Type == LogonTrigger && task.Triggers[1].Enabled &&
            SameUser((string?)task.Triggers[1].UserId, sid) &&
            task.Actions.Count == 1 && task.Actions[1].Type == Execute &&
            string.IsNullOrEmpty((string?)task.Actions[1].Arguments) &&
            string.Equals((string)task.Actions[1].Path, executable, StringComparison.OrdinalIgnoreCase);
    }

    // Scheduler may return the account name even when we supplied a SID.
    private static bool SameUser(string? account, string sid)
    {
        if (string.IsNullOrWhiteSpace(account)) return false;
        if (account == sid) return true;
        try { return new NTAccount(account).Translate(typeof(SecurityIdentifier)).Value == sid; }
        catch (IdentityNotMappedException) { return false; }
    }

    public void Set(bool enabled)
    {
        if (!IsAdministrator)
            throw new InvalidOperationException("Закройте Relay через «Выход» и один раз запустите его от имени администратора под той же учётной записью.");
        var sid = CurrentSid();
        dynamic scheduler = Connect();
        dynamic folder = scheduler.GetFolder(@"\");
        bool exists = Find((object)folder, sid) is not null;
        if (!enabled)
        {
            if (exists) folder.DeleteTask(Name(sid), 0);
            return;
        }
        object task = Definition((object)scheduler, sid);
        folder.RegisterTaskDefinition(Name(sid), task, exists ? Update : Create, sid, null, InteractiveToken, null);
    }
}
