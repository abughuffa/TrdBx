// using System.Text.RegularExpressions;
// using CleanArchitecture.Blazor.Application.Features.Common;
// using CleanArchitecture.Blazor.Domain.Enums;

// namespace CleanArchitecture.Blazor.Application.TrdBx.Services;

// public class SubscriptionSharedLogicx :PriceSharedLogic
// {
//     // ─────────────────────────────────────────────────────────────────
//     // LEAP-YEAR POLICY (leap-aware daily rate)
//     //
//     // The annual package fee is spread across the *actual* number of
//     // days in the subscription's start year:
//     //     DailyFees = packageFee / DaysInYear(ssDate.Year)
//     //
//     // Consequences:
//     //   • Full-year sub starting BEFORE Feb 29 in a leap year:
//     //       Days = 366, rate = fee/366  → customer pays exactly `fee`.
//     //   • Full-year sub starting AFTER Feb 29 in a leap year:
//     //       Days = 365, rate = fee/366  → customer pays 365/366 × fee
//     //       (≈ 0.27% undercharge — the Feb-29 day is refunded).
//     //   • Partial-to-year-end: proportional to that year's length. ✅
//     //   • Non-leap year: identical to the classic /365 behaviour. ✅
//     // ─────────────────────────────────────────────────────────────────
//     private static int DaysInYear(int year) => DateTime.IsLeapYear(year) ? 366 : 365;


//     public Task<SubscriptionTaskResult> ActivateAsync(TrackingUnit unit, ServiceLog serviceLog, DateOnly taskDate,CPrice cprice, CancellationToken cancellationToken)
//         => ExecuteForSingleUnitAsync(unit, serviceLog, taskDate, cprice, SubscriptionAction.Activate, cancellationToken);

//     public Task<SubscriptionTaskResult> ActivateGprsAsync(TrackingUnit unit, ServiceLog serviceLog, DateOnly taskDate,CPrice cprice, CancellationToken cancellationToken)
//         => ExecuteForSingleUnitAsync(unit, serviceLog, taskDate, cprice, SubscriptionAction.ActivateGprs, cancellationToken);

//     public Task<SubscriptionTaskResult> ActivateHostingAsync(TrackingUnit unit, ServiceLog serviceLog, DateOnly taskDate,CPrice cprice, CancellationToken cancellationToken)
//         => ExecuteForSingleUnitAsync(unit, serviceLog, taskDate, cprice, SubscriptionAction.ActivateHosting, cancellationToken);

//     public Task<SubscriptionTaskResult> DeactivateAsync(TrackingUnit unit, ServiceLog serviceLog, DateOnly taskDate,CPrice cprice, CancellationToken cancellationToken)
//         => ExecuteForSingleUnitAsync(unit, serviceLog, taskDate, cprice, SubscriptionAction.Deactivate,cancellationToken);

//     public Task<SubscriptionTaskResult> MerageSubscriptions(TrackingUnit replacedUnit, TrackingUnit selectedUnit, ServiceLog serviceLog, SubPackage targetPackage, DateOnly taskDate, List<CPrice> cprices, CancellationToken cancellationToken)
//         => ExecuteForTwoUnitsAsync(replacedUnit, selectedUnit, serviceLog, targetPackage, taskDate, cprices, cancellationToken);

//     // ------------------------------------------------------------------
//     // Core dispatch
//     // ------------------------------------------------------------------
//     private async Task<SubscriptionTaskResult> ExecuteForSingleUnitAsync(
//         TrackingUnit unit, ServiceLog serviceLog, DateOnly taskDate,CPrice cprice, SubscriptionAction action, CancellationToken cancellationToken)
//     {
//         if (!IsAllowed(unit.UStatus, action))
//         {
//             return new SubscriptionTaskResult(
//                 false, unit.UStatus, 0, 0,
//                 $"Action {action} not allowed on status {unit.UStatus}.");
//         }

//         return action == SubscriptionAction.Deactivate
//             ? await HandleDeactivateAsync(unit, serviceLog, taskDate, cprice, cancellationToken)
//             : await HandleActivationAsync(unit, serviceLog, taskDate, cprice, action, cancellationToken);
//     }

//     // ------------------------------------------------------------------
//     // MERGE / REPLACE
//     //   ru (replaced unit)  -> UStatus.Recovered
//     //   su (selected unit)  -> InstalledActiveGprs / InstalledActiveHosting / InstalledActive
//     //   cprices[0] = prices of ru's model+customer, cprices[1] = prices of su's model+customer
//     //
//     // Rules (derived from Replace-03.xlsx):
//     //  RU (only when ru is InstalledActive* and has a current subscription):
//     //     SeDate <  taskDate  -> create "مستحق" period  (ru.SeDate → taskDate, unbilled)
//     //     SeDate == taskDate  -> nothing
//     //     SeDate >  taskDate  -> not billed : close it at taskDate ("إنهاء ... سابق غير مسدد")
//     //                            billed     : close it at taskDate ("نقل بقية ...") and
//     //                                         TRANSFER its remaining value to su
//     //  SU:
//     //     no transfer         -> exactly like Activate / ActivateGprs / ActivateHosting
//     //     transfer            -> remaining value of ru (+ remaining value of su's current
//     //                            subscription when su.SeDate > taskDate, which is closed at taskDate)
//     //                            is converted to days at su's new daily rate
//     // ------------------------------------------------------------------
//     private async Task<SubscriptionTaskResult> ExecuteForTwoUnitsAsync(
//         TrackingUnit ru, TrackingUnit su, ServiceLog serviceLog,
//         SubPackage targetPackage, DateOnly taskDate,
//         List<CPrice> cprices, CancellationToken cancellationToken)
//     {
//         cancellationToken.ThrowIfCancellationRequested();
 
//         if (cprices is null || cprices.Count < 2)
//         {
//             return new SubscriptionTaskResult(false, ru.UStatus, 0, 0,
//                 "Two CPrice objects are required: [0] replaced unit, [1] selected unit.");
//         }
 
//         if (!IsMergeAllowed(ru.UStatus, su.UStatus))
//         {
//             return new SubscriptionTaskResult(false, ru.UStatus, 0, 0,
//                 $"Merge not allowed: replaced unit status {ru.UStatus}, selected unit status {su.UStatus}.");
//         }
 
//         var ruPrice = cprices[0];
//         var suPrice = cprices[1];
 
//         var action = MergeAction(targetPackage);
//         var targetPkg = TargetPackage(action);
//         var targetStatus = TargetStatus(action);
//         var targetFee = GetFee(targetPkg, suPrice);
 
//         var ruCurrent = ru.Subscriptions?.MaxBy(x => x.Id);
//         var suCurrent = su.Subscriptions?.MaxBy(x => x.Id);
//         var suSeBefore = suCurrent?.SeDate;
 
//         bool ruWasActive = ru.UStatus is UStatus.InstalledActive
//             or UStatus.InstalledActiveGprs
//             or UStatus.InstalledActiveHosting;
 
//         int subsBefore = serviceLog.Subscriptions?.Count ?? 0;
//         int updated = 0;
 
//         bool transfer = false;
//         decimal transferFees = 0m;
//         SubPackageFees ruPkg = default;
 
//         // ── RU side ──────────────────────────────────────────────────
//         if (ruWasActive && ruCurrent is not null)
//         {
//             if (ruCurrent.SeDate < taskDate)
//             {
//                 // Outstanding period (مستحق), same as DeactivateAsync.
//                 CreateSubscription(
//                     ru, serviceLog,
//                     ssDate: ruCurrent.SeDate,
//                     seDate: taskDate,
//                     package: ruCurrent.LastPaidFees,
//                     packageFee: GetFee(ruCurrent.LastPaidFees, ruPrice),
//                     description: GetDueDesc(ruCurrent.LastPaidFees),
//                     isBilled: false);
//             }
//             else if (ruCurrent.SeDate > taskDate)
//             {
//                 var ruBilled = ruCurrent.ServiceLog?.IsBilled ?? false;
 
//                 if (ruBilled)
//                 {
//                     // Remaining value is computed BEFORE the period is closed.
//                     transfer = true;
//                     ruPkg = ruCurrent.LastPaidFees;
//                     transferFees = (ruCurrent.SeDate.DayNumber - taskDate.DayNumber) * ruCurrent.DailyFees;
 
//                     ruCurrent.SeDate = taskDate;
//                     ruCurrent.Description = GetTransferOutDesc(ruPkg);
//                 }
//                 else
//                 {
//                     ruCurrent.SeDate = taskDate;
//                     ruCurrent.Description = GetRuEndingUnpaidDesc(ruCurrent.LastPaidFees);
//                 }
//                 updated++;
//             }
//             // SeDate == taskDate → nothing to do.
//         }
 
//         ru.UStatus = UStatus.Recovered;
 
//         // ── SU side ──────────────────────────────────────────────────
//         if (!transfer)
//         {
//             // Behaves exactly like a normal activation of a New/Reserved/Used unit.
//             await HandleActivationAsync(su, serviceLog, taskDate, suPrice, action, cancellationToken);
 
//             if (suCurrent is not null && suCurrent.SeDate != suSeBefore)
//                 updated++;
//         }
//         else
//         {
//             bool suHasRemaining = suCurrent is not null && suCurrent.SeDate > taskDate;
 
//             if (suHasRemaining)
//             {
//                 var suBilled = suCurrent!.ServiceLog?.IsBilled ?? false;
 
//                 transferFees += (suCurrent.SeDate.DayNumber - taskDate.DayNumber) * suCurrent.DailyFees;
 
//                 suCurrent.SeDate = taskDate;
//                 suCurrent.Description = GetMergeSuEndingDesc(suCurrent.LastPaidFees, suBilled);
//                 updated++;
//             }
 
//             var newSeDate = taskDate.AddDays(DeservedDays(transferFees, targetFee, taskDate.Year));
 
//             var desc = suHasRemaining
//                 ? GetMergeDesc(targetPkg)
//                 : GetTransferInDesc(ruPkg, targetPkg);
 
//             CreateSubscription(su, serviceLog, taskDate, newSeDate, targetPkg, targetFee, desc, isBilled: false);
 
//             su.UStatus = targetStatus;
//         }
 
//         int created = (serviceLog.Subscriptions?.Count ?? 0) - subsBefore;
 
//         return new SubscriptionTaskResult(
//             true, su.UStatus, created, updated,
//             $"Merged. Replaced unit → {ru.UStatus}, selected unit → {su.UStatus}. {created} created, {updated} updated.");
//     }
//     // ------------------------------------------------------------------
//     // DEACTIVATE
//     // ------------------------------------------------------------------
//     private async Task<SubscriptionTaskResult> HandleDeactivateAsync(TrackingUnit unit, ServiceLog serviceLog, DateOnly taskDate,CPrice cprice, CancellationToken cancellationToken)
//     {
//         //var current = await GetCurrentSubscriptionAsync(db,unit);

//         var current = unit.Subscriptions?.MaxBy(x => x.Id);

//         unit.UStatus = UStatus.InstalledInactive;

//         int created = 0;

//         if (current is not null && current.SeDate < taskDate)
//         {
//             // Only "current.SeDate < taskDate" produces an outstanding (مستحق) period.

//             //var cprice = await GetCustomPriceAsync(unit.CustomerId, unit.TrackingUnitModelId);
//             var fee =  GetFee(current.LastPaidFees, cprice);

//             //var cprice = await PriceProvider.GetCPriceAsync(_db, unit.TrackingUnitModelId);
//             //var fee =  PriceProvider.GetFee(current.LastPaidFees, cprice);

//             CreateSubscription(
//                 unit,
//                 serviceLog,
//                 ssDate: current.SeDate,
//                 seDate: taskDate,
//                 package: current.LastPaidFees,
//                 packageFee: fee,
//                 description: GetDueDesc(current.LastPaidFees),
//                 isBilled: false);

//             created++;
//         }
//         // SeDate == taskDate or SeDate > taskDate → nothing to do.

//         // if (applyChanges)
//         //     {
//         //         await db.SaveChangesAsync(cancellationToken);
//         //     }
//         return new SubscriptionTaskResult(
//             true, unit.UStatus, created, 0,
//             $"Deactivated. {created} subscription(s) created.");
//     }

//     // ------------------------------------------------------------------
//     // ACTIVATE / ACTIVATEGPRS / ACTIVATEHOSTING
//     // ------------------------------------------------------------------
//     private async Task<SubscriptionTaskResult> HandleActivationAsync(
//         TrackingUnit unit, ServiceLog serviceLog, DateOnly taskDate, CPrice cprice, SubscriptionAction action, CancellationToken cancellationToken)
//     {
//         var targetPkg = TargetPackage(action);
//         var targetStatus = TargetStatus(action);

//        // var cprice = await GetCPrice(_db, unit.CustomerId, unit.TrackingUnitModelId);
//         var targetFee =  GetFee(targetPkg, cprice);

//         // var cprice = await PriceProvider.GetCPriceAsync(_db, unit.TrackingUnitModelId);
//         // var targetFee = PriceProvider.GetFee(targetPkg, cprice);
//         var lastDayOfYear = new DateOnly(taskDate.Year, 12, 31);

//         //var current = await GetCurrentSubscriptionAsync(db,unit);

//         var current = unit.Subscriptions?.MaxBy(x => x.Id);

//         bool isNew = unit.UStatus is UStatus.New or UStatus.Reserved;
//         bool wasActive = unit.UStatus is UStatus.InstalledActive
//             or UStatus.InstalledActiveGprs
//             or UStatus.InstalledActiveHosting;

//         unit.UStatus = targetStatus;

//         int created = 0;
//         int updated = 0;

//         // (A) New / Reserved  OR  no current subscription
//         if (isNew || current is null)
//         {
//             var desc = isNew
//                 ? GetFirstSubDesc(targetPkg)
//                 : GetPartialDesc(targetPkg);

//             var seDate = isNew
//                 ? taskDate.AddYears(1)
//                 : lastDayOfYear;

//             CreateSubscription(unit, serviceLog, taskDate, seDate, targetPkg, targetFee, desc, isBilled: false);
//             created++;

//             return new SubscriptionTaskResult(
//                 true, unit.UStatus, created, updated,
//                 $"Activated as {targetPkg}. {created} subscription(s) created.");
//         }

//         // (B) Existing current subscription
//         if (current.SeDate < taskDate)
//         {
//             // If the unit was Active, close the previous period with a "مستحق" sub
//             if (wasActive)
//             {

//                 var curFee =  GetFee(current.LastPaidFees, cprice);
//                 //var curFee = PriceProvider.GetFee(current.LastPaidFees, cprice);
//                 CreateSubscription(unit, serviceLog, current.SeDate, taskDate,
//                     current.LastPaidFees, curFee,
//                     GetDueDesc(current.LastPaidFees), isBilled: false);
//                 created++;
//             }

//             // Add the new partial subscription
//             CreateSubscription(unit, serviceLog, taskDate, lastDayOfYear,
//                 targetPkg, targetFee, GetPartialDesc(targetPkg), isBilled: false);
//             created++;
//         }
//         else if (current.SeDate == taskDate)
//         {
//             // Only the new partial subscription
//             CreateSubscription(unit, serviceLog, taskDate, lastDayOfYear,
//                 targetPkg, targetFee, GetPartialDesc(targetPkg), isBilled: false);
//             created++;
//         }
//         else // current.SeDate > taskDate
//         {
//             var isBilled = current.ServiceLog?.IsBilled ?? false;

//             if (wasActive)
//             {
//                 // Active upgrade: billed → "السابق", not billed → "قيمة…"
//                 current.SeDate = taskDate;
//                 current.Description = isBilled
//                     ? GetEndingDesc(current.LastPaidFees, isBilled: true)
//                     : GetDueDesc(current.LastPaidFees);
//             }
//             else
//             {
//                 // Used / Inactive: always "إنهاء…"
//                 current.SeDate = taskDate;
//                 current.Description = GetEndingDesc(current.LastPaidFees, isBilled);
//             }
//             updated++;

//             var newSeDate = RecalculateSeDate(taskDate, current, targetFee);
//             var recalcDesc = wasActive
//                 ? GetRecalcActiveDesc(targetPkg)
//                 : GetRecalcInactiveDesc(targetPkg);

//             // Active upgrades inherit IsBilled; Used/Inactive resets to false.
//             var newIsBilled = wasActive ? isBilled : false;

//             CreateSubscription(unit, serviceLog, taskDate, newSeDate,
//                 targetPkg, targetFee, recalcDesc, newIsBilled);
//             created++;
//         }

//             // if (applyChanges)
//             //     {
//             //         await db.SaveChangesAsync(cancellationToken);
//             //     }
//         return new SubscriptionTaskResult(
//             true, unit.UStatus, created, updated,
//             $"Activated as {targetPkg}. {created} created, {updated} updated.");
//     }

//     // ------------------------------------------------------------------
//     // Recalculation (spec steps 5–7).  Inherently leap-aware because
//     // DayNumber subtraction counts Feb 29 correctly.
//     //   remainingDays = current.SeDate − taskDate
//     //   remainingFees = remainingDays × current.DailyFees
//     //   deservedDays  = ceil(remainingFees / newFee)
//     //   newSeDate     = taskDate + deservedDays
//     // NOTE: newFee here is the ANNUAL fee; see MerageSubscriptions notes
//     //       (DeservedDays below divides by the daily rate instead).
//     // ------------------------------------------------------------------
//     private static DateOnly RecalculateSeDate(DateOnly taskDate, Subscription current, decimal newFee)
//     {
//         if (newFee <= 0) return taskDate;
//         var remainingDays = current.SeDate.DayNumber - taskDate.DayNumber;
//         var remainingFees = remainingDays * current.DailyFees;
 
//         // decimal.Ceiling rounds any value with a fractional part up toward positive infinity to the next whole number.
//         var ratio = remainingFees / newFee;
//         var deservedDays = (int)(ratio >= 0 ? decimal.Ceiling(ratio) : decimal.Floor(ratio));
 
//         return taskDate.AddDays(deservedDays);
//     }
//     // ------------------------------------------------------------------
//     // Helpers
//     // ------------------------------------------------------------------
//     private void CreateSubscription(
//         TrackingUnit unit,
//         ServiceLog serviceLog,
//         DateOnly ssDate,
//         DateOnly seDate,
//         SubPackageFees package,
//         decimal packageFee,          // raw annual fee for `package`
//         string description,
//         bool isBilled)
//     {
//         serviceLog.IsBilled = isBilled;

//         serviceLog.Subscriptions.Add(new Subscription
//         {
//             TrackingUnitId = unit.Id,
//             LastPaidFees = package,
//             Description = description,
//             SsDate = ssDate,
//             SeDate = seDate,
//             // ▼ Leap-aware daily rate ▼
//             DailyFees = packageFee / DaysInYear(ssDate.Year),
//         });

//     }

//     // ------------------------------------------------------------------
//     // Arabic description builders
//     // ------------------------------------------------------------------
//     private static string PackageNum(SubPackageFees f) => f switch
//     {
//         SubPackageFees.GprsFees => "ف1",
//         SubPackageFees.HostFees => "ف2",
//         SubPackageFees.FullFees => "ف3",
//         _ => throw new ArgumentOutOfRangeException(nameof(f))
//     };

//     private static string GetFirstSubDesc(SubPackageFees f)
//         => $"دورة أول اشتراك {PackageNum(f)} لمدة سنة من تاريخ التركيب.";

//     private static string GetPartialDesc(SubPackageFees f)
//         => $"دورة اشتراك {PackageNum(f)} جزئية من تاريخ التنفيد حتى اخر يوم بالسنة الحالية.";

//     private static string GetDueDesc(SubPackageFees f)
//         => $"قيمة اشتراك {PackageNum(f)} مستحق حتى تاريخ التنفيذ.";

//     private static string GetEndingDesc(SubPackageFees f, bool isBilled)
//         => isBilled
//             ? $"إنهاء اشتراك {PackageNum(f)} السابق بتاريخ التنفيذ."
//             : $"إنهاء اشتراك {PackageNum(f)} غير مسدد بتاريخ التنفيذ.";

//     private static string GetRecalcActiveDesc(SubPackageFees f)
//         => $"دورة اشتراك {PackageNum(f)} من تاريخ التنفيذ حتى تاريخ معالجة الباقة.";

//     private static string GetRecalcInactiveDesc(SubPackageFees f)
//         => $"دورة اشتراك {PackageNum(f)} من تاريخ التنفيذ حتى تاريخ معالجة القيمة.";

//     // Merge-only descriptions
//     private static string GetRuEndingUnpaidDesc(SubPackageFees f)
//         => $"إنهاء اشتراك {PackageNum(f)} سابق غير مسدد بتاريخ التنفيذ.";
//     private static string GetTransferOutDesc(SubPackageFees f)
//         => $"نقل بقية اشتراك {PackageNum(f)} السابق إلى الوحدة البديلة.";
//     private static string GetTransferInDesc(SubPackageFees from, SubPackageFees to)
//         => $"نقل ومعالجة اشتراك {PackageNum(from)} من الوحدة المستبدلة كاشتراك {PackageNum(to)} للوحدة البديلة.";
//     private static string GetMergeDesc(SubPackageFees to)
//         => $"نقل ومعالجة ودمج اشتراكات كاشتراك {PackageNum(to)} للفترات المتبقية من الوحدة المستبدلة و البديلة.";
//     private static string GetMergeSuEndingDesc(SubPackageFees f, bool isBilled) => isBilled
//         ? $"إنهاء اشتراك {PackageNum(f)} بتاريخ التنفيذ."
//         : $"إنهاء اشتراك {PackageNum(f)} غير مسدد بتاريخ التنفيذ.";

 
//     // remainingFees / (annualFee / DaysInYear)  → whole days, rounded up.
//     // The ratio is rounded to 6 decimals first so that decimal division noise
//     // (e.g. 100.0000000000000000000000001) never adds a phantom extra day.
//     private static int DeservedDays(decimal remainingFees, decimal annualFee, int year)
//     {
//         if (annualFee <= 0m || remainingFees <= 0m) return 0;
 
//         var newDailyFees = annualFee / DaysInYear(year);
//         var ratio = Math.Round(remainingFees / newDailyFees, 6, MidpointRounding.AwayFromZero);
//         return (int)decimal.Ceiling(ratio);
//     }
 
//     // ------------------------------------------------------------------
//     // Status / action rules
//     // ------------------------------------------------------------------
//     private bool IsAllowed(UStatus status, SubscriptionAction action) => action switch
//     {
//         SubscriptionAction.Activate => status is
//             UStatus.New or UStatus.Reserved or UStatus.Used or
//             UStatus.InstalledInactive or UStatus.InstalledActiveGprs or
//             UStatus.InstalledActiveHosting,
 
//         SubscriptionAction.ActivateGprs => status is
//             UStatus.New or UStatus.Reserved or UStatus.Used or
//             UStatus.InstalledInactive or UStatus.InstalledActive or
//             UStatus.InstalledActiveHosting,
 
//         SubscriptionAction.ActivateHosting => status is
//             UStatus.New or UStatus.Reserved or UStatus.Used or
//             UStatus.InstalledInactive or UStatus.InstalledActive or
//             UStatus.InstalledActiveGprs,
 
//         SubscriptionAction.Deactivate => status is
//             UStatus.InstalledActive or UStatus.InstalledActiveGprs or
//             UStatus.InstalledActiveHosting,
 
//         _ => false
//     };
 
//     private static bool IsMergeAllowed(UStatus ruStatus, UStatus suStatus)
//         => (ruStatus is UStatus.InstalledInactive
//                 or UStatus.InstalledActiveGprs
//                 or UStatus.InstalledActiveHosting
//                 or UStatus.InstalledActive)
//            && (suStatus is UStatus.New
//                 or UStatus.Reserved
//                 or UStatus.Used);
 
//     private static SubscriptionAction MergeAction(SubPackage package) => package switch
//     {
//         SubPackage.ActiveGprs => SubscriptionAction.ActivateGprs,
//         SubPackage.ActiveHosting => SubscriptionAction.ActivateHosting,
//         SubPackage.Active => SubscriptionAction.Activate,
//         _ => throw new ArgumentOutOfRangeException(nameof(package))
//     };

//     private UStatus TargetStatus(SubscriptionAction action) => action switch
//     {
//         SubscriptionAction.Activate => UStatus.InstalledActive,
//         SubscriptionAction.ActivateGprs => UStatus.InstalledActiveGprs,
//         SubscriptionAction.ActivateHosting => UStatus.InstalledActiveHosting,
//         SubscriptionAction.Deactivate => UStatus.InstalledInactive,
//         _ => throw new ArgumentOutOfRangeException(nameof(action))
//     };

//     private SubPackageFees TargetPackage(SubscriptionAction action) => action switch
//     {
//         SubscriptionAction.Activate => SubPackageFees.FullFees,
//         SubscriptionAction.ActivateGprs => SubPackageFees.GprsFees,
//         SubscriptionAction.ActivateHosting => SubPackageFees.HostFees,
//         _ => throw new ArgumentOutOfRangeException(nameof(action))
//     };


//     private static decimal GetFee(SubPackageFees package, CPrice cprice) => package switch
//     {
//         SubPackageFees.GprsFees => cprice.Gprs,
//         SubPackageFees.HostFees => cprice.Host,
//         SubPackageFees.FullFees => (cprice.Host + cprice.Gprs),
//         _ => throw new ArgumentOutOfRangeException(nameof(package))
//     };

// }