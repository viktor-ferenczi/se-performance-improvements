# PhysicsClusterSettings

[Source](../../../../../Shared/Patches/Physics/PhysicsClusterSettings.cs)

Sets the normal game's reorder padding on clients and servers. The stock
tree uses half of its ideal world size as padding, so the setting also
changes the ideal world size and the related border and split thresholds.
The absolute maximum world size and the implicit teleport threshold keep
their game values. Worlds adopt the new rules as their placement changes.

The client requests the current server setting over a reliable ModAPI
message on join and every five seconds while connected. It accepts a
versioned, range-checked reply from the authenticated server. The override
expires after 15 seconds without a reply, and is cleared immediately on
session or connection changes. The player’s slider remains the saved local
preference.

A host running the client plugin answers requests the same way as the
dedicated server plugin.
