// using System.Text;
// using System.Text.RegularExpressions;
// using CleanArchitecture.Blazor.Domain.Enums;

// namespace CleanArchitecture.Blazor.Application.TrdBx.Services;
// public class PriceSharedLogic : SerialForSharedLogic
// {

//     public static async Task<decimal>  GetServicePriceAsync(IApplicationDbContext cnx, ServiceTask serviceTask)
//     {
//         // Get the Ccs record
//         var sp = await cnx.ServicePrices.SingleOrDefaultAsync(c => c.ServiceTask == serviceTask);
//         //return sp == null ? 0.0m : sp.Price;
//         return sp?.Price ?? 0.0m;
        
//     }
//     public static async Task<CPrice>  GetCustomPriceAsync(IApplicationDbContext cnx, int customerId, int umId)
//     {
//         // Get the Ccs record
//         var cc = await cnx.Customers.SingleOrDefaultAsync(c => c.Id == customerId) ?? throw new Exception("Cc record not found");
//         var um = await cnx.TrackingUnitModels.SingleOrDefaultAsync(c => c.Id == umId) ?? throw new Exception("TrackingUnitModel record not found");
//         // Determine which Id to use based on the BillingPlan
//         var cId = cc.BillingPlan == BillingPlan.Advanced ? (int)cc.ParentId! : cc.Id;

//         var cusPrice = await cnx.CusPrices
//             .SingleOrDefaultAsync(cp => cp.CustomerId == cId && cp.TrackingUnitModelId == umId);

//         if (cusPrice != null)
//         {
//             return new CPrice
//             {
//                 TrackingUnitModelId = cusPrice.TrackingUnitModelId,
//                 Price = cusPrice.Price,
//                 Host = cusPrice.Host,
//                 Gprs = cusPrice.Gprs
//             };
//         }
//         else
//         {
//             return new CPrice
//             {
//                 TrackingUnitModelId = um.Id,
//                 Price = um.DefaultPrice,
//                 Host = um.DefaultHost,
//                 Gprs = um.DefaultGprs
//             };
//         }
//     }

// }




// public class SerialForSharedLogic
// {
//     internal static async Task<string> GenerateSerialNoAsync(IApplicationDbContext cnx, string serialFor, DateOnly? date)
//     {
//         var now = date is null ? DateOnly.FromDateTime(DateTime.Now) : date;
//         var prefix = $"{now:yyyyMM}-";
//         var sequenceNumber = 1;
//         var serialNo = string.Empty;

//         switch (serialFor)
//         {
//             case "TrackedAsset":
//                 {
//                     // Get latest asset number for current month
//                     var lastTrackedAsset = await cnx.TrackedAssets.Where(i => i.TrackedAssetNo.StartsWith(prefix)).AsNoTracking().OrderByDescending(i => i.TrackedAssetNo).FirstOrDefaultAsync();
//                     if (lastTrackedAsset != null)
//                     {
//                         var match = Regex.Match(lastTrackedAsset.TrackedAssetNo, @$"^{prefix}(\d+)$");
//                         if (match.Success && int.TryParse(match.Groups[1].Value, out int lastSequence))
//                         {
//                             sequenceNumber = lastSequence + 1;
//                         }
//                     }
//                     serialNo = $"{prefix}{sequenceNumber:D3}";
//                     break;
//                 }

//             case "ServiceLog":
//                 {

//                     // Get latest serviceLog number for current month
//                     var lastserviceLog = await cnx.ServiceLogs.Where(i => i.ServiceNo.StartsWith(prefix)).AsNoTracking().OrderByDescending(i => i.ServiceNo).FirstOrDefaultAsync();
//                     if (lastserviceLog != null)
//                     {
//                         var match = Regex.Match(lastserviceLog.ServiceNo, @$"^{prefix}(\d+)$");
//                         if (match.Success && int.TryParse(match.Groups[1].Value, out int lastSequence))
//                         {
//                             sequenceNumber = lastSequence + 1;
//                         }
//                     }
//                     serialNo = $"{prefix}{sequenceNumber:D3}";
//                     break;
//                 }

//             case "Invoice":
//                 {
//                     // Get latest invoice number for current month
//                     var lastInvoice = await cnx.Invoices.Where(i => i.InvoiceNo.StartsWith(prefix)).AsNoTracking().OrderByDescending(i => i.InvoiceNo).FirstOrDefaultAsync();
//                     if (lastInvoice != null)
//                     {
//                         var match = Regex.Match(lastInvoice.InvoiceNo, @$"^{prefix}(\d+)$");
//                         if (match.Success && int.TryParse(match.Groups[1].Value, out int lastSequence))
//                         {
//                             sequenceNumber = lastSequence + 1;
//                         }
//                     }
//                     serialNo = $"{prefix}{sequenceNumber:D3}";
//                     break;
//                 }
//             case "Ticket":
//                 {
//                     // Get latest ticket number for current month
//                     var lastTicket = await cnx.Tickets.Where(i => i.TicketNo.StartsWith(prefix)).AsNoTracking().OrderByDescending(i => i.TicketNo).FirstOrDefaultAsync();
//                     if (lastTicket != null)
//                     {
//                         var match = Regex.Match(lastTicket.TicketNo, @$"^{prefix}(\d+)$");
//                         if (match.Success && int.TryParse(match.Groups[1].Value, out int lastSequence))
//                         {
//                             sequenceNumber = lastSequence + 1;
//                         }
//                     }
                    
//                     serialNo = $"{prefix}{sequenceNumber:D3}";
//                     break;
//                 }


//             default:
//                 {
//                     throw new NotImplementedException($"Couldn't create serial number for Object {serialFor}, which passed!");
//                 }
//         }
//         return serialNo;
//     }
// }
