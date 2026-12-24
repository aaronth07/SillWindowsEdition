using System;
using System.Collections.Generic;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Sill.Display;

internal static class SetupReceipt
{
    internal const string Owner = "Setup.owner";
    internal const string Package = "SillDisplay.inf-name";

    internal static DirectorySecurity Access()
    {
        var acl = new DirectorySecurity();
        acl.SetSecurityDescriptorSddlForm("O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)");
        return acl;
    }

    // Recover only our protected, unregistered setup directory. Never accept
    // a device receipt, a foreign file or a link as part of a partial install.
    internal static bool Interrupted(string directory, string owner, IEnumerable<string> payload)
    {
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
        const AccessControlSections parts = AccessControlSections.Access | AccessControlSections.Owner;
        var actual = Directory.GetAccessControl(directory, parts);
        if (!actual.AreAccessRulesProtected ||
            !actual.GetOwner(typeof(SecurityIdentifier)).Equals(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)) ||
            actual.GetSecurityDescriptorSddlForm(AccessControlSections.Access) !=
                Access().GetSecurityDescriptorSddlForm(AccessControlSections.Access)) return false;
        return HasOnlySetupFiles(directory, owner, payload);
    }

    internal static bool HasOnlySetupFiles(string directory, string owner, IEnumerable<string> payload)
    {
        var allowed = new HashSet<string>(payload, StringComparer.OrdinalIgnoreCase) { Owner, Package, Package + ".writing" };
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            if (!allowed.Contains(Path.GetFileName(path)) ||
                (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
        var marker = new FileInfo(Path.Combine(directory, Owner));
        return marker.Exists && marker.Length <= 256 && File.ReadAllText(marker.FullName) == owner;
    }
}
