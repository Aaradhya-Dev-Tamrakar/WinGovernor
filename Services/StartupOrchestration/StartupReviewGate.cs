using System;
using System.Collections.Generic;
using WinGovernor.Models;

namespace WinGovernor.Services.StartupOrchestration
{
    /// <summary>
    /// Enforces the mandatory per-entry decision gate before any startup profile can be applied.
    /// Every eligible entry must have an explicit decision, and protected entries may never be overridden.
    /// </summary>
    public sealed class StartupReviewGate
    {
        public StartupReviewValidationResult Validate(
            StartupInventorySnapshot inventory,
            StartupProfilePlan plan)
        {
            ArgumentNullException.ThrowIfNull(inventory);
            ArgumentNullException.ThrowIfNull(plan);

            var decisions = new Dictionary<string, StartupDecision>(StringComparer.OrdinalIgnoreCase);
            if (plan.Decisions != null)
            {
                foreach (var kvp in plan.Decisions)
                    decisions[kvp.Key] = kvp.Value;
            }

            var undecided = new List<string>();
            var protectedOverrides = new List<string>();
            var errors = new List<string>();

            foreach (var entry in inventory.Entries)
            {
                bool hasDecision = decisions.TryGetValue(entry.EntryId, out var decision);

                if (!entry.IsEligible)
                {
                    if (hasDecision && decision != StartupDecision.LeaveUnderWindowsControl)
                    {
                        protectedOverrides.Add(entry.EntryId);
                        errors.Add($"Protected entry '{entry.EntryId}' ({entry.ProtectionReason}) cannot be assigned '{decision}'; it must remain under Windows control.");
                    }
                    continue;
                }

                if (!hasDecision || decision == StartupDecision.Undecided)
                {
                    undecided.Add(entry.EntryId);
                    errors.Add($"Eligible entry '{entry.EntryId}' ('{entry.DisplayName}') requires an explicit decision before applying.");
                }
            }

            bool isValid = undecided.Count == 0 && protectedOverrides.Count == 0;
            return new StartupReviewValidationResult(isValid, undecided, protectedOverrides, errors);
        }
    }
}
