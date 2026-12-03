import type { Schemas } from "@/lib/api/client";

export const spreadsheetType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

function escapeXml(value: string) {
  return value.replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;").replaceAll('"', "&quot;");
}

function excelColumn(index: number) {
  let column = "";
  for (let value = index + 1; value; value = Math.floor((value - 1) / 26)) {
    column = String.fromCharCode(65 + (value - 1) % 26) + column;
  }
  return column;
}

export async function spreadsheetBlob(data: Schemas["SpreadsheetContent"]) {
  const { default: JSZip } = await import("jszip");
  const zip = new JSZip();
  const schema = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
  const pkg = "http://schemas.openxmlformats.org/package/2006";
  const office = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
  const content = "application/vnd.openxmlformats-officedocument.spreadsheetml";
  const sheets = data.sheets.map((sheet, index) => ({ ...sheet, index: index + 1 }));

  zip.file("[Content_Types].xml", `<Types xmlns="${pkg}/content-types">
    <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
    <Default Extension="xml" ContentType="application/xml"/>
    <Override PartName="/xl/workbook.xml" ContentType="${content}.sheet.main+xml"/>
    ${sheets.map(({ index }) => `<Override PartName="/xl/worksheets/sheet${index}.xml" ContentType="${content}.worksheet+xml"/>`).join("")}
  </Types>`);
  zip.file("_rels/.rels", `<Relationships xmlns="${pkg}/relationships"><Relationship Id="rId1" Type="${office}/officeDocument" Target="xl/workbook.xml"/></Relationships>`);
  zip.file("xl/_rels/workbook.xml.rels", `<Relationships xmlns="${pkg}/relationships">
    ${sheets.map(({ index }) => `<Relationship Id="rId${index}" Type="${office}/worksheet" Target="worksheets/sheet${index}.xml"/>`).join("")}
  </Relationships>`);
  zip.file("xl/workbook.xml", `<workbook xmlns="${schema}" xmlns:r="${office}"><sheets>
    ${sheets.map(({ name, index }) => `<sheet name="${escapeXml(name)}" sheetId="${index}" r:id="rId${index}"/>`).join("")}
  </sheets></workbook>`);

  for (const sheet of sheets) {
    const rows = [sheet.columns.map((column) => column.label), ...sheet.rows.map((row) => sheet.columns.map((column) => row.cells[column.key]?.v))];
    const xml = rows.map((row, index) => {
      const number = index + 1;
      const cells = row.map((value, col) => {
        const ref = `${excelColumn(col)}${number}`;
        if (typeof value === "number" && Number.isFinite(value)) return `<c r="${ref}"><v>${value}</v></c>`;
        if (typeof value === "boolean") return `<c r="${ref}" t="b"><v>${Number(value)}</v></c>`;
        return value == null ? "" : `<c r="${ref}" t="inlineStr"><is><t xml:space="preserve">${escapeXml(String(value))}</t></is></c>`;
      });
      return `<row r="${number}">${cells.join("")}</row>`;
    });
    zip.file(`xl/worksheets/sheet${sheet.index}.xml`, `<worksheet xmlns="${schema}"><sheetData>${xml.join("")}</sheetData></worksheet>`);
  }

  return zip.generateAsync({ type: "blob", mimeType: spreadsheetType, compression: "DEFLATE" });
}
