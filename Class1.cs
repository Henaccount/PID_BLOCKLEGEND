// AutoCAD .NET plugin for Plant 3D / P&ID
// Command: PID_BLOCKLEGEND
//
// What this does:
// - Scans model space for all block definitions actually used by the drawing,
//   including blocks referenced directly by BlockReference entities, nested block
//   references inside block definitions, and block-table references that may be
//   stored inside custom entities (Plant/ P&ID objects) via ObjectId properties,
//   extension dictionary XRecords, or ObjectIdCollections.
// - Builds a table-like legend to the right of the model extents. For each used
//   block it inserts a BlockReference (so the real symbol appears) and a text label
//   with the block name. The label height is chosen from representative text in
//   the drawing so sizes match existing text.
// - Uses btr.Bounds (cast to Extents3d) where possible to size and scale symbols,
//   with fallbacks to GeometricExtents or a safe default if Bounds are not available.
//
// Notes:
// - Load with NETLOAD and run PID_BLOCKLEGEND
// - Designed to be robust with Plant 3D P&ID entities; however Plant 3D internals
//   can vary by version. If you still miss symbols please run a REGEN and re-run,
//   or tell me what Plant 3D entity names you have so I can extend the detection.
// - You can tweak layout parameters (margins, cell sizes) below to taste.
//
// Author: adapted for Henaccount (you). Use at your own risk.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.Runtime;

[assembly: CommandClass(typeof(BlockLegendCommandNamespace.BlockLegendCommand))]

namespace BlockLegendCommandNamespace
{
    public class BlockLegendCommand
    {
        [CommandMethod("PID_BLOCKLEGEND")]
        public void CreatePidBlockLegend()
        {
            Document doc = Application.DocumentManager.MdiActiveDocument;
            Database db = doc.Database;
            Editor ed = doc.Editor;

            try
            {
                using (Transaction tr = db.TransactionManager.StartTransaction())
                {
                    BlockTable bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    BlockTableRecord ms = (BlockTableRecord)tr.GetObject(bt[BlockTableRecord.ModelSpace], OpenMode.ForRead);

                    // 1) Gather block definitions used in the drawing
                    HashSet<ObjectId> usedBtrIds = new HashSet<ObjectId>();
                    HashSet<ObjectId> visitedBtrIds = new HashSet<ObjectId>();

                    // Iterate modelspace entities
                    foreach (ObjectId entId in ms)
                    {
                        try
                        {
                            Entity ent = tr.GetObject(entId, OpenMode.ForRead) as Entity;
                            if (ent == null) continue;

                            CollectBlocksFromEntity(ent, tr, usedBtrIds, visitedBtrIds);
                        }
                        catch
                        {
                            // ignore problematic entities
                        }
                    }

                    if (usedBtrIds.Count == 0)
                    {
                        ed.WriteMessage("\nNo block references found in model space.");
                        tr.Commit();
                        return;
                    }

                    // 2) Compute model extents to position legend to the right
                    Extents3d modelExtents;
                    bool extentsOk = TryGetModelSpaceExtents(ms, tr, out modelExtents);
                    if (!extentsOk)
                    {
                        modelExtents = new Extents3d(new Point3d(0, 0, 0), new Point3d(0, 0, 0));
                        ed.WriteMessage("\nUnable to compute model extents accurately; placing legend near origin.");
                    }

                    // 3) Determine text height representative of drawing
                    double repTextHeight = GetRepresentativeTextHeight(ms, tr);
                    if (repTextHeight <= 0) repTextHeight = 0.2; // fallback

                    // 4) Create / ensure legend layer exists
                    string legendLayerName = "PID_BLOCK_LEGEND";
                    LayerTable lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                    if (!lt.Has(legendLayerName))
                    {
                        lt.UpgradeOpen();
                        LayerTableRecord ltr = new LayerTableRecord
                        {
                            Name = legendLayerName,
                            Color = Color.FromColorIndex(ColorMethod.ByAci, 3) // green-ish
                        };
                        lt.Add(ltr);
                        tr.AddNewlyCreatedDBObject(ltr, true);
                    }

                    // 5) Prepare blocks list (filter skippables) and sort
                    List<Tuple<string, ObjectId>> blocks = new List<Tuple<string, ObjectId>>();
                    foreach (ObjectId btrId in usedBtrIds)
                    {
                        try
                        {
                            BlockTableRecord btr = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                            string name = btr.Name;
                            if (IsSkippableBlockDefinition(name)) continue;
                            blocks.Add(Tuple.Create(name, btrId));
                        }
                        catch { }
                    }
                    if (blocks.Count == 0)
                    {
                        ed.WriteMessage("\nNo suitable blocks to add to legend (all skipped).");
                        tr.Commit();
                        return;
                    }
                    blocks.Sort((a, b) => string.Compare(a.Item1, b.Item1, StringComparison.OrdinalIgnoreCase));

                    // 6) Layout parameters (tweakable)
                    double margin = Math.Max(1.0, repTextHeight * 4.0); // gap from drawing extents to legend start
                    double cellWidth = Math.Max(5.0, repTextHeight * 12.0);  // width per legend cell
                    double cellHeight = Math.Max(repTextHeight * 8.0, repTextHeight * 6.0); // height per legend cell
                    double textHeight = repTextHeight; // match representative text height
                    double startX = modelExtents.MaxPoint.X + margin;
                    double startY = modelExtents.MaxPoint.Y; // top align with model top

                    // Determine number per column based on model height to mimic a table
                    int numPerColumn = (int)Math.Max(1, Math.Floor((modelExtents.MaxPoint.Y - modelExtents.MinPoint.Y + 2 * margin) / cellHeight));
                    if (numPerColumn <= 0) numPerColumn = blocks.Count;
                    if (numPerColumn > blocks.Count) numPerColumn = blocks.Count;

                    // 7) Insert blocks and labels into model space (ms)
                    ms.UpgradeOpen();

                    for (int i = 0; i < blocks.Count; i++)
                    {
                        int row = i % numPerColumn;
                        int col = i / numPerColumn;

                        string bname = blocks[i].Item1;
                        ObjectId btrId = blocks[i].Item2;

                        // Cell top-center insertion point for the symbol
                        double insX = startX + col * (cellWidth + margin);
                        double insY = startY - row * (cellHeight + margin);

                        Point3d symbolCenter = new Point3d(insX, insY - (cellHeight * 0.15), 0); // slightly below top edge

                        // Determine block extents using btr.Bounds if available (requested)
                        double scale = 1.0;
                        try
                        {
                            BlockTableRecord btr = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                            Extents3d btrExt = new Extents3d();
                            bool haveExtents = false;

                            // Try Bounds (user requested)
                            try
                            {
                                object boundsObj = btr.Bounds;
                                if (boundsObj != null)
                                {
                                    btrExt = (Extents3d)boundsObj;
                                    haveExtents = true;
                                }
                            }
                            catch
                            {
                                haveExtents = false;
                            }

                            // fallback to GeometricExtents
                            if (!haveExtents)
                            {
                                try
                                {
                                    btrExt = (Extents3d) btr.Bounds;
                                    haveExtents = true;
                                }
                                catch
                                {
                                    haveExtents = false;
                                    btrExt = new Extents3d(new Point3d(0, 0, 0), new Point3d(1, 1, 0));
                                }
                            }

                            double bw = Math.Max(1e-6, btrExt.MaxPoint.X - btrExt.MinPoint.X);
                            double bh = Math.Max(1e-6, btrExt.MaxPoint.Y - btrExt.MinPoint.Y);

                            // Fit symbol into top ~60% of cell height, and 90% of width
                            double sx = (cellWidth * 0.9) / bw;
                            double sy = (cellHeight * 0.6) / bh;
                            double candidate = Math.Min(sx, sy);
                            if (candidate > 0 && !double.IsInfinity(candidate) && !double.IsNaN(candidate))
                                scale = candidate;
                        }
                        catch
                        {
                            scale = 1.0;
                        }

                        // Insert the actual block reference (the real symbol)
                        BlockReference brNew = new BlockReference(symbolCenter, btrId)
                        {
                            Layer = legendLayerName,
                            ScaleFactors = new Scale3d(scale),
                            Rotation = 0.0
                        };
                        ms.AppendEntity(brNew);
                        tr.AddNewlyCreatedDBObject(brNew, true);

                        // Create label centered under the symbol
                        double labelX = insX;
                        double labelY = insY - (cellHeight * 0.55); // below symbol
                        DBText label = new DBText
                        {
                            Position = new Point3d(labelX, labelY, 0),
                            Height = textHeight,
                            TextString = bname,
                            Rotation = 0.0,
                            Layer = legendLayerName,
                            HorizontalMode = TextHorizontalMode.TextCenter,
                            VerticalMode = TextVerticalMode.TextVerticalMid,
                            AlignmentPoint = new Point3d(labelX, labelY, 0)
                        };

                        ms.AppendEntity(label);
                        tr.AddNewlyCreatedDBObject(label, true);

                        // Optional: draw a faint rectangle around the cell to make it look like a table cell
                        try
                        {
                            // Create a lightweight polyline rectangle
                            Polyline rect = new Polyline(4)
                            {
                                Layer = legendLayerName
                            };
                            double left = insX - cellWidth * 0.5;
                            double right = insX + cellWidth * 0.5;
                            double top = insY + cellHeight * 0.5;
                            double bottom = insY - cellHeight * 0.5;
                            rect.AddVertexAt(0, new Point2d(left, top), 0, 0, 0);
                            rect.AddVertexAt(1, new Point2d(right, top), 0, 0, 0);
                            rect.AddVertexAt(2, new Point2d(right, bottom), 0, 0, 0);
                            rect.AddVertexAt(3, new Point2d(left, bottom), 0, 0, 0);
                            rect.Closed = true;

                            // Make rectangle light (ACI 8 = Gray) and thin by using layer color as-is
                            ms.AppendEntity(rect);
                            tr.AddNewlyCreatedDBObject(rect, true);
                        }
                        catch
                        {
                            // ignore rectangle failures
                        }
                    }

                    tr.Commit();
                    ed.WriteMessage($"\nLegend created with {blocks.Count} blocks on layer \"{legendLayerName}\".");
                }
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage("\nError creating block legend: " + ex.Message);
            }
        }

        // Recursively collect block definition and nested block definitions referenced by the block definition.
        private void CollectBlockAndNested(ObjectId btrId, Transaction tr, HashSet<ObjectId> used, HashSet<ObjectId> visited)
        {
            if (btrId.IsNull || used.Contains(btrId))
                return;

            if (visited.Contains(btrId))
                return;

            visited.Add(btrId);

            try
            {
                BlockTableRecord btr = (BlockTableRecord)tr.GetObject(btrId, OpenMode.ForRead);
                if (IsSkippableBlockDefinition(btr.Name))
                    return;

                used.Add(btrId);

                foreach (ObjectId entId in btr)
                {
                    try
                    {
                        Entity ent = tr.GetObject(entId, OpenMode.ForRead) as Entity;
                        if (ent == null) continue;

                        if (ent is BlockReference nestedBr)
                        {
                            ObjectId nestedBtrId = nestedBr.BlockTableRecord;
                            if (!nestedBtrId.IsNull)
                                CollectBlockAndNested(nestedBtrId, tr, used, visited);
                        }
                        else
                        {
                            // also inspect nested entities for potential objectid references
                            CollectBlocksFromEntity(ent, tr, used, visited);
                        }
                    }
                    catch
                    {
                        // ignore problematic child entities
                    }
                }
            }
            catch
            {
                // ignore unreadable block definitions
            }
        }

        // Inspect an entity for any references to block definitions:
        // - direct BlockReference
        // - ObjectId or ObjectIdCollection properties that point to BlockTableRecord
        // - extension dictionary XRecords containing hard/soft pointers (typed values 330/360/340)
        // - nested object collections discovered via reflection
        private void CollectBlocksFromEntity(Entity ent, Transaction tr, HashSet<ObjectId> used, HashSet<ObjectId> visited)
        {
            if (ent == null) return;

            // Direct block reference
            if (ent is BlockReference br)
            {
                ObjectId btrId = br.BlockTableRecord;
                if (!btrId.IsNull)
                    CollectBlockAndNested(btrId, tr, used, visited);
            }

            // Try extension dictionary XRecords (may contain ObjectIds)
            try
            {
                if (ent.ExtensionDictionary != ObjectId.Null)
                {
                    DBDictionary extDict = (DBDictionary)tr.GetObject(ent.ExtensionDictionary, OpenMode.ForRead);
                    foreach (DBDictionaryEntry entry in extDict)
                    {
                        try
                        {
                            DBObject obj = tr.GetObject(entry.Value, OpenMode.ForRead);
                            if (obj is Xrecord xr)
                            {
                                ResultBuffer rb = xr.Data;
                                if (rb != null)
                                {
                                    foreach (TypedValue tv in rb)
                                    {
                                        try
                                        {
                                            // DXF group code 330/360/340 etc may be an ObjectId
                                            if (tv.Value is ObjectId xid && !xid.IsNull)
                                            {
                                                TryAddBlockFromObjectId(xid, tr, used, visited);
                                            }
                                        }
                                        catch { }
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }

            // Reflect over public properties to find ObjectId / collections of ObjectId
            try
            {
                PropertyInfo[] props = ent.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);
                foreach (PropertyInfo pi in props)
                {
                    // skip indexers and properties that are not readable
                    if (!pi.CanRead || pi.GetIndexParameters().Length > 0) continue;

                    object val = null;
                    try
                    {
                        val = pi.GetValue(ent, null);
                    }
                    catch
                    {
                        continue;
                    }
                    if (val == null) continue;

                    // If it's an ObjectId
                    if (val is ObjectId oid)
                    {
                        TryAddBlockFromObjectId(oid, tr, used, visited);
                    }
                    else
                    {
                        // If it's an ObjectIdCollection or IEnumerable<ObjectId>
                        if (val is ObjectIdCollection oidCol)
                        {
                            foreach (ObjectId oid2 in oidCol)
                                TryAddBlockFromObjectId(oid2, tr, used, visited);
                        }
                        else if (val is IEnumerable enumVal)
                        {
                            foreach (object item in enumVal)
                            {
                                if (item is ObjectId oid3)
                                    TryAddBlockFromObjectId(oid3, tr, used, visited);
                            }
                        }
                    }
                }
            }
            catch
            {
                // reflection can fail for some custom types; ignore safely
            }
        }

        // Helper: if the ObjectId references a BlockTableRecord, collect it and nested blocks
        private void TryAddBlockFromObjectId(ObjectId oid, Transaction tr, HashSet<ObjectId> used, HashSet<ObjectId> visited)
        {
            if (oid.IsNull) return;
            try
            {
                DBObject obj = tr.GetObject(oid, OpenMode.ForRead);
                if (obj is BlockTableRecord btr)
                {
                    CollectBlockAndNested(oid, tr, used, visited);
                }
            }
            catch
            {
                // ignore
            }
        }

        private bool IsSkippableBlockDefinition(string name)
        {
            if (string.IsNullOrEmpty(name)) return true;
            if (name.StartsWith("*")) return true; // anonymous blocks
            if (name.Equals(BlockTableRecord.PaperSpace, StringComparison.OrdinalIgnoreCase)) return true;
            if (name.Equals(BlockTableRecord.ModelSpace, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Determine a representative text height from drawing by sampling DBText and MText in modelspace
        private double GetRepresentativeTextHeight(BlockTableRecord ms, Transaction tr)
        {
            List<double> heights = new List<double>();
            foreach (ObjectId entId in ms)
            {
                try
                {
                    Entity ent = tr.GetObject(entId, OpenMode.ForRead) as Entity;
                    if (ent == null) continue;

                    if (ent is DBText dt)
                    {
                        if (dt.Height > 0) heights.Add(dt.Height);
                    }
                    else if (ent is MText mt)
                    {
                        if (mt.TextHeight > 0) heights.Add(mt.TextHeight);
                    }
                    else if (ent is AttributeDefinition ad)
                    {
                        if (ad.Height > 0) heights.Add(ad.Height);
                    }
                }
                catch { }
            }

            if (heights.Count == 0) return 0.0;

            // return median to avoid outliers
            heights.Sort();
            int mid = heights.Count / 2;
            if (heights.Count % 2 == 0)
                return (heights[mid - 1] + heights[mid]) / 2.0;
            else
                return heights[mid];
        }

        // Compute modelspace extents using provided transaction
        private bool TryGetModelSpaceExtents(BlockTableRecord ms, Transaction tr, out Extents3d extents)
        {
            extents = new Extents3d();
            bool first = true;
            foreach (ObjectId entId in ms)
            {
                try
                {
                    Entity ent = tr.GetObject(entId, OpenMode.ForRead) as Entity;
                    if (ent == null) continue;

                    Extents3d e;
                    try
                    {
                        e = ent.GeometricExtents;
                    }
                    catch
                    {
                        continue;
                    }

                    if (first)
                    {
                        extents = e;
                        first = false;
                    }
                    else
                    {
                        extents.AddExtents(e);
                    }
                }
                catch { }
            }

            return !first;
        }
    }
}