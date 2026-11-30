using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Tilemaps;
#if UNITY_EDITOR
using UnityEditor;
#endif

public sealed class ProceduralRoomTestController : MonoBehaviour
{
    [Serializable]
    public sealed class Doorway
    {
        public Tilemap room;
        public Vector3Int[] cells; // Three actual door tiles that make a doorway, in world-grid coordinates.
        public Vector3Int centre; // The middle cell of the three doorway tiles, in world-grid coordinates.
        public Vector3Int tangent; // Direction along the doorway, not out of it (for understanding if Horizontal, Vertical or Diagonal).
        public Vector3Int outward; // Direction perpendicular to the doorway, pointing away from the room and into empty space.
        public int shiftUsed; // Number of cells of the doorway's movement budget already used during corridor recovery.
        public Vector3Int exterior; // First centreline probe, 1 cell outside the room.
    }

    [SerializeField] private Grid worldGrid; // The grid the world is generated on
    [SerializeField] private Tilemap[] roomPrefabs; // The room pool to generate from
    [SerializeField] private TileBase doorTile; // The doortile to search for and register "doorways"
    [SerializeField] private TileBase roomTile; // The room tile if a doorway needs to be removed
    [Min(1)] [SerializeField] private float maxDoorDistance = 18f; // How far to search (Unity units) to make a door connection

    [Serializable] public sealed class DoorPair { public Doorway a, b; } // A pair of linked doorways that need connection
    private List<Tilemap> rooms = new List<Tilemap>(); // All the placed rooms in the network
    private List<DoorPair> pairs = new List<DoorPair>(); // All the pairs in the network
    public Grid WorldGrid => worldGrid; // Getter for the world grid
    public TileBase DoorTile => doorTile; // Getter for the door tile
    public TileBase RoomTile => roomTile; // Getter for the room tile
    public IReadOnlyList<Tilemap> Rooms => rooms; // Read-only access to the list of placed rooms.
    public IReadOnlyList<DoorPair> Pairs => pairs; // Read-only access to the list of active doorway pairs.

    // Neighbour cells (4x Cardinals, 4x Diagonals)
    private static readonly Vector3Int[] Neighbours8 =
    {
        new Vector3Int(1, 0, 0), new Vector3Int(-1, 0, 0),
        new Vector3Int(0, 1, 0), new Vector3Int(0, -1, 0),
        new Vector3Int(1, 1, 0), new Vector3Int(1, -1, 0),
        new Vector3Int(-1, 1, 0), new Vector3Int(-1, -1, 0)
    };

    // How is a door (3x Door tiles) oriented? (Horizontal, Vertical, Diagnonal)
    private static readonly Vector3Int[] DoorAxes =
    {
        new Vector3Int(1, 0, 0), new Vector3Int(0, 1, 0),
        new Vector3Int(1, 1, 0), new Vector3Int(1, -1, 0)
    };

    [ContextMenu("Shuffle Rooms")]
    public void ShuffleRooms() // Place down the rooms in the array without any overlaps
    {
        // Check if we should ignore this command
        if (!worldGrid || !doorTile || !roomTile || doorTile == roomTile || roomPrefabs == null || roomPrefabs.Length < 2 || Array.Exists(roomPrefabs, r => !r))
        {
            Debug.LogError("Assign Grid, distinct room/door tiles and at least two prefabs.", this);
            return;
        }

        // Remove previously placed rooms.
        ClearRooms();

        // Create a randomly seeded number generator.
        var random = new System.Random(Guid.NewGuid().GetHashCode());

        try
        {
            // Attempt to generate a connected layout up to 40 times.
            for (int attempt = 0; attempt < 40; attempt++)
            {
                // Check if room placement and doorway pairing were successful.
                if (TryLayout(random))
                {
                    // Seal any unpaired doorways.
                    SealUnusedDoors();
                    Debug.Log($"Placed {rooms.Count} connected rooms, {pairs.Count} pairs.", this);
                    return;
                }

                // Clear the failed layout before trying again.
                ClearRooms();
            }

            // Report failure if all attempts have been exhausted.
            Debug.LogError("No connected layout found in 40 attempts. Increase door distance or check prefab doors.", this);
        }
        catch (Exception e)
        {
            // Clean up and report any unexpected errors.
            ClearRooms();
            Debug.LogError(e.Message, this);
        }
    }

    private bool TryLayout(System.Random random)
    {
        // Randomise the order in which rooms are placed.
        var prefabs = new List<Tilemap>(roomPrefabs);
        Shuffle(prefabs, random);

        // Track occupied cells and available unpaired doorways.
        var occupied = new HashSet<Vector3Int>();
        var free = new List<Doorway>();

        foreach (var prefab in prefabs)
        {
            // Instantiate the room under the shared grid.
            var room = Instantiate(prefab, worldGrid.transform, false);
            rooms.Add(room);
            bool placed = false;

            // Allow up to 160 placement attempts per room.
            for (int trial = 0; trial < 160 && !placed; trial++)
            {
                // Reset position and randomly rotate and flip the room.
                room.transform.localPosition = Vector3.zero;
                room.transform.localRotation = Quaternion.Euler(0, 0, random.Next(4) * 90);
                room.transform.localScale = new Vector3(random.Next(2) * 2 - 1, random.Next(2) * 2 - 1, 1);

                // Read the room's occupied cells and discover its doorways.
                var shape = ReadRoom(room, out var red);
                var doors = DiscoverDoors(room, shape, red, shape);
                if (doors.Count == 0) continue;

                // Place the first room without requiring a doorway partner.
                if (occupied.Count == 0)
                {
                    occupied.UnionWith(shape);
                    free.AddRange(doors);
                    placed = true;
                    continue;
                }

                // Reject the layout if there are no available connections.
                if (free.Count == 0) return false;

                // Randomly select a doorway from each room.
                var a = free[random.Next(free.Count)];
                var b = doors[random.Next(doors.Count)];

                // Calculate a position near the existing doorway,
                // biased towards its outward direction.
                var delta = a.centre - b.centre + a.outward * random.Next(3, 11)
                    + new Vector3Int(random.Next(-8, 9), random.Next(-8, 9), 0);

                // Move the room into its proposed grid position.
                room.transform.localPosition = worldGrid.CellToLocal(delta) - worldGrid.CellToLocal(Vector3Int.zero);

                // Recalculate occupied cells and reject overlapping rooms.
                shape = ReadRoom(room, out red);
                if (shape.Overlaps(occupied)) continue;

                // Prevent rooms from touching, including diagonally.
                bool touching = false;
                foreach (var c in shape)
                    foreach (var d in Neighbours8)
                        if (occupied.Contains(c + d)) { touching = true; break; }
                if (touching) continue;

                // Rediscover doorways using the room's new position.
                doors = DiscoverDoors(room, shape, red, shape);

                // Find the originally selected doorway at its new coordinates.
                var targetCentre = b.centre + delta;
                b = doors.Find(d => d.centre == targetCentre);

                // Ensure the selected doorways are within pairing range.
                if (b == null || !Near(a, b)) continue;

                // Combine existing and proposed room occupancy.
                var combined = new HashSet<Vector3Int>(occupied);
                combined.UnionWith(shape);

                // Collect all paired and unpaired doorways for validation.
                var check = new List<Doorway>(free);
                check.AddRange(doors);
                foreach (var pair in pairs) { check.Add(pair.a); check.Add(pair.b); }

                // Reject placements that obstruct any doorway's exterior.
                bool blocked = false;
                foreach (var d in check)
                    foreach (var c in d.cells)
                        if (combined.Contains(c + d.outward)) blocked = true;
                if (blocked) continue;

                // Register the new doorway pair.
                pairs.Add(new DoorPair { a = a, b = b });

                // Remove paired doors and register remaining available doors.
                free.Remove(a);
                doors.Remove(b);
                free.AddRange(doors);

                // Accept the room placement and update occupancy.
                occupied = combined;
                placed = true;
            }

            // Reject the entire layout if a room could not be placed.
            if (!placed) return false;
        }

        // All rooms now form a connected spanning tree.
        // Pair remaining nearby doorways to create additional routes.
        while (true)
        {
            Doorway a = null, b = null;
            float best = float.PositiveInfinity;

            // Search all remaining doorway combinations.
            for (int i = 0; i < free.Count; i++)
                for (int j = i + 1; j < free.Count; j++)
                {
                    // Ignore incompatible or out-of-range doorways.
                    if (!Near(free[i], free[j])) continue;

                    // Prioritise the closest valid doorway pair.
                    float distance = Distance(free[i], free[j]);
                    if (distance < best) { best = distance; a = free[i]; b = free[j]; }
                }

            // Stop when no further valid pairs can be found.
            if (a == null) break;

            // Register the pair and remove both doors from availability.
            pairs.Add(new DoorPair { a = a, b = b });
            free.Remove(a);
            free.Remove(b);
        }

        // Room placement and doorway pairing completed successfully.
        return true;
    }

    // Paired doorway canditate distance check
    private float Distance(Doorway a, Doorway b) => Vector3.Distance(
        worldGrid.GetCellCenterWorld(a.centre), worldGrid.GetCellCenterWorld(b.centre));

    // Set paired candiates as nearby or not
    private bool Near(Doorway a, Doorway b) => a.room != b.room && Distance(a,b) <= maxDoorDistance;




    // RECOVERY IF CORRIDOORS FAIL AFTER GENERATION

    // Propose moving a doorway along its existing wall by a maximum of one cell.
    // Used by the corridor system to recover failed connections without moving rooms.
    public Doorway ProposeShift(Doorway door, int step)
    {
        // A step of zero represents keeping the original doorway unchanged.
        if (step == 0) return door;

        // Reject movement beyond one cell or if the doorway has already shifted.
        if (Math.Abs(step) != 1 || door.shiftUsed != 0) return null;

        // Calculate the movement along the doorway's tangent (-1 or +1).
        var delta = door.tangent * step;

        // Retrieve the room's shape, door tiles and global room occupancy.
        var shape = ReadRoom(door.room, out var red);
        var all = GetOccupiedCells();

        // Calculate the proposed new positions of the three doorway cells.
        var cells = Array.ConvertAll(door.cells, c => c + delta);

        // Exclude the original doorway from collision checks,
        // allowing the proposed doorway to overlap its previous position.
        red.ExceptWith(door.cells);

        foreach (var c in cells)
        {
            // Ensure the shifted doorway remains within the existing room
            // and does not overlap another doorway.
            if (!shape.Contains(c) || red.Contains(c)) return null;

            // Prevent the shifted doorway from touching another doorway.
            foreach (var n in Neighbours8)
                if (red.Contains(c + n)) return null;
        }

        // Ensure the doorway still faces outwards into unobstructed space.
        if (!IsOutward(cells, door.outward, shape, red, all)) return null;

        // Return a proposed doorway with updated coordinates and exhausted shift budget.
        // The actual room tiles remain unchanged until the proposal is committed.
        return new Doorway
        {
            room = door.room,
            cells = cells,
            centre = door.centre + delta,
            tangent = door.tangent,
            outward = door.outward,
            exterior = door.exterior + delta,
            shiftUsed = 1
        };
    }
    // Check whether two doorways meet the pairing requirements.
    public bool PairInRange(Doorway a, Doorway b) => Near(a, b);

    // Commit approved doorway shifts and update the registered pair.
    public void CommitShift(DoorPair pair, Doorway a, Doorway b)
    {
        ApplyShift(pair.a, a); ApplyShift(pair.b, b);
        pair.a = a; pair.b = b;
        MarkChanged();
    }

    // Replace the original doorway tiles and paint the doorway at its new position.
    private void ApplyShift(Doorway old, Doorway next)
    {
        if (old == next) return;
        foreach (var c in old.cells) old.room.SetTile(old.room.WorldToCell(worldGrid.GetCellCenterWorld(c)), roomTile);
        foreach (var c in next.cells) next.room.SetTile(next.room.WorldToCell(worldGrid.GetCellCenterWorld(c)), doorTile);
        next.room.RefreshAllTiles();
    }

    // Check whether removing a doorway pair would leave any rooms disconnected.
    public bool CanRemove(DoorPair excluded)
    {
        if (rooms.Count < 2) return false;
        var visited = new HashSet<Tilemap> { rooms[0] };
        bool changed;
        do
        {
            changed = false;
            foreach (var p in pairs)
            {
                if (p == excluded) continue;
                if (visited.Contains(p.a.room)) changed |= visited.Add(p.b.room);
                if (visited.Contains(p.b.room)) changed |= visited.Add(p.a.room);
            }
        } while (changed);
        return visited.Count == rooms.Count;
    }

    // Remove the pair and seal its doorways if the network remains connected.
    public bool RemovePair(DoorPair pair)
    {
        if (!CanRemove(pair)) return false;
        pairs.Remove(pair); SealUnusedDoors(); MarkChanged(); return true;
    }
    // Mark the component and scene as modified so changes can be saved in the Unity Editor.
    private void MarkChanged()
    {
#if UNITY_EDITOR
        if (!Application.isPlaying) { EditorUtility.SetDirty(this); UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(gameObject.scene); }
#endif
    }

    // Replace all unpaired doorway tiles with standard room tiles.
    private void SealUnusedDoors()
    {
        // Collect all doorway cells belonging to registered pairs.
        var used = new HashSet<Vector3Int>();
        foreach (var p in pairs) { used.UnionWith(p.a.cells); used.UnionWith(p.b.cells); }

        // Find and replace unused doorway tiles in each room.
        foreach (var room in rooms)
        {
            ReadRoom(room, out var red);
            foreach (var c in red)
                if (!used.Contains(c)) room.SetTile(room.WorldToCell(worldGrid.GetCellCenterWorld(c)), roomTile);

            // Refresh the Tilemap to update neighbouring Rule Tiles.
            room.RefreshAllTiles();
        }

        // Ensure changes made outside Play Mode can be saved.
#if UNITY_EDITOR
        if (!Application.isPlaying) { EditorUtility.SetDirty(this); UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(gameObject.scene); }
#endif
    }

    // Return all occupied room cells in world-grid coordinates.
    public HashSet<Vector3Int> GetOccupiedCells()
    {
        var occupied = new HashSet<Vector3Int>();
        foreach (var room in rooms) occupied.UnionWith(ReadRoom(room, out _));
        return occupied;
    }

    // Remove all generated rooms, corridors and doorway pairs.
    [ContextMenu("Clear Rooms")]
    public void ClearRooms()
    {
        // Clear any existing corridors first.
        var preview = GetComponent<ProceduralCorridorTestController>();
        if (preview) preview.ClearCorridors();

        // Destroy room instances using the appropriate method for the current mode.
        foreach (var room in rooms)
        {
            if (!room) continue;
            if (Application.isPlaying) { room.gameObject.SetActive(false); Destroy(room.gameObject); }
            else DestroyImmediate(room.gameObject);
        }

        rooms.Clear(); pairs.Clear();

#if UNITY_EDITOR
        if (!Application.isPlaying) { EditorUtility.SetDirty(this); UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(gameObject.scene); }
#endif
    }

    // Randomise the order of a list using the Fisher-Yates shuffle algorithm.
    private static void Shuffle<T>(List<T> list, System.Random random)
    { for (int i = list.Count - 1; i > 0; i--) { int j = random.Next(i + 1); T t = list[i]; list[i] = list[j]; list[j] = t; } }

    // Read a room's occupied cells and separately identify its doorway tiles.
    private HashSet<Vector3Int> ReadRoom(Tilemap room, out HashSet<Vector3Int> redCells)
    {
        var occupied = new HashSet<Vector3Int>();
        redCells = new HashSet<Vector3Int>();

        // Iterate through all painted tiles within the Tilemap bounds.
        foreach (Vector3Int local in room.cellBounds.allPositionsWithin)
        {
            TileBase tile = room.GetTile(local);
            if (tile == null) continue;
            if (local.z != 0) throw new InvalidOperationException("Room tiles must be painted on z=0.");

            // Convert room-local cells into world-grid coordinates,
            // accounting for rotation, reflection and translation.
            Vector3 world = room.GetCellCenterWorld(local);
            Vector3Int global = worldGrid.WorldToCell(world);
            Vector3 gridLocalDifference = worldGrid.transform.InverseTransformVector(
                world - worldGrid.GetCellCenterWorld(global));

            // Validate that the transformed tiles align with the shared grid.
            float tolerance = worldGrid.cellSize.x * 0.001f;
            if (global.z != 0 || gridLocalDifference.sqrMagnitude > tolerance * tolerance)
                throw new InvalidOperationException($"{room.name}: tile {local} is not aligned to the world grid. Check transforms, anchor and cell size.");

            // Prevent multiple tiles from occupying the same grid cell.
            if (!occupied.Add(global))
                throw new InvalidOperationException($"{room.name}: multiple tiles mapped to {global}.");

            // Record doorway cells separately.
            if (tile == doorTile) redCells.Add(global);
        }

        if (occupied.Count == 0) throw new InvalidOperationException($"{room.name} has no painted tiles.");
        return occupied;
    }

    // Identify valid three-tile doorways and determine their outward directions.
    private List<Doorway> DiscoverDoors(Tilemap room, HashSet<Vector3Int> occupied,
        HashSet<Vector3Int> redCells, HashSet<Vector3Int> allRooms)
    {
        var result = new List<Doorway>();
        var remaining = new HashSet<Vector3Int>(redCells);
        var ordered = new List<Vector3Int>(redCells);
        ordered.Sort(CompareCells);

        foreach (var first in ordered)
        {
            if (!remaining.Remove(first)) continue;

            // Group all red tiles that touch by an edge OR corner.
            var component = new HashSet<Vector3Int> { first };
            var queue = new Queue<Vector3Int>();
            queue.Enqueue(first);

            // Flood fill to discover the complete doorway group.
            while (queue.Count > 0)
            {
                Vector3Int cell = queue.Dequeue();
                foreach (var step in Neighbours8)
                {
                    Vector3Int next = cell + step;
                    if (!remaining.Remove(next)) continue;
                    component.Add(next);
                    queue.Enqueue(next);
                }
            }

            // Validate that the group contains exactly three tiles in a straight line.
            if (component.Count != 3 || !TryGetLine(component, out var centre, out var tangent))
            {
                Debug.LogWarning($"{room.name}: invalid door group near {first}. Expected exactly three straight door tiles; found {component.Count}.", room);
                continue;
            }

            // Calculate the doorway's cells and perpendicular direction.
            var cells = new[] { centre - tangent, centre, centre + tangent };
            var normal = new Vector3Int(-tangent.y, tangent.x, 0);

            // Test both sides of the doorway to determine which faces outwards.
            bool positive = IsOutward(cells, normal, occupied, redCells, allRooms);
            bool negative = IsOutward(cells, -normal, occupied, redCells, allRooms);

            // Reject doorways without a clearly defined interior and exterior.
            if (positive == negative)
            {
                Debug.LogWarning($"{room.name}: doorway {centre} has no clear inside/outside. Paint it on an exterior boundary with empty cells on one side.", room);
                continue;
            }

            // Register the validated doorway.
            var outward = positive ? normal : -normal;
            result.Add(new Doorway
            {
                room = room,
                cells = cells,
                centre = centre,
                tangent = tangent,
                outward = outward,
                exterior = centre + outward
            });
        }

        // Return doorways in a consistent coordinate order.
        result.Sort((a, b) => CompareCells(a.centre, b.centre));
        return result;
    }

    // Determine whether three doorway cells form a straight line and identify its centre and axis.
    private static bool TryGetLine(HashSet<Vector3Int> group, out Vector3Int centre, out Vector3Int axis)
    {
        foreach (var c in group)
            foreach (var d in DoorAxes)
            {
                if (!group.Contains(c - d) || !group.Contains(c + d)) continue;
                centre = c;
                axis = d;
                return true;
            }
        centre = axis = Vector3Int.zero;
        return false;
    }

    // Validate whether a given direction points from the room interior into empty space.
    private static bool IsOutward(Vector3Int[] cells, Vector3Int normal,
        HashSet<Vector3Int> occupied, HashSet<Vector3Int> red, HashSet<Vector3Int> allRooms)
    {
        // Probe one normal step on either side of each door tile.
        int insideCount = 0;
        for (int i = 0; i < cells.Length; i++)
        {
            // The exterior must be completely unobstructed.
            if (allRooms.Contains(cells[i] + normal)) return false;

            // Check for room tiles on the interior side.
            Vector3Int inside = cells[i] - normal;
            bool filled = occupied.Contains(inside) && !red.Contains(inside);

            // The centre doorway tile must have an interior tile behind it.
            if (i == 1 && !filled) return false;
            if (filled) insideCount++;
        }

        // At least two of the three doorway tiles must border the room interior.
        return insideCount >= 2;
    }

    // Sort grid coordinates by X first, then Y.
    private static int CompareCells(Vector3Int a, Vector3Int b)
    {
        int x = a.x.CompareTo(b.x);
        return x != 0 ? x : a.y.CompareTo(b.y);
    }

    // Visualise registered doorway pairs using yellow Gizmo lines.
    private void OnDrawGizmos()
    {
        if (!worldGrid) return;
        Gizmos.color = Color.yellow;
        foreach (var p in pairs)
            Gizmos.DrawLine(worldGrid.GetCellCenterWorld(p.a.centre), worldGrid.GetCellCenterWorld(p.b.centre));
    }
}
