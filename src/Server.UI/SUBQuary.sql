SELECT U."SNo",
       U."UnitName",
       U."UStatus",
       S.id,
       S."SeDate"
    
FROM public."TrackingUnits" U JOIN "Subscriptions" S ON U.id = S."TrackingUnitId"
WHERE U."CustomerId" = 1185 AND U."UStatus" = 4