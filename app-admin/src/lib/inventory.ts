export interface StockRow {
  LocationID: number;
  Quantity: number;
}

/** Returns only the locations whose edited quantity differs from the stored quantity. */
export function changedStock(
  records: StockRow[],
  edits: Record<number, string>,
): { locationId: number; quantity: number }[] {
  return records.flatMap((record) => {
    const edited = edits[record.LocationID];
    if (edited === undefined) return [];
    const quantity = Number(edited);
    return quantity === record.Quantity
      ? []
      : [{ locationId: record.LocationID, quantity }];
  });
}
