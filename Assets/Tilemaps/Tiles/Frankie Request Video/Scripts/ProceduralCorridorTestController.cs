using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Tilemaps;

[RequireComponent(typeof(ProceduralRoomTestController))]
public sealed class ProceduralCorridorTestController : MonoBehaviour
{
    [SerializeField] private Tilemap corridorTilemap; // Tilemap used to paint generated corridors.
    [SerializeField] private TileBase corridorTile; // Tile asset used for corridor cells.
    [Range(3, 5)][SerializeField] private int corridorSize = 3; // Corridor width in cells.

    private int lastPair = -1; // Index of the previously generated random pair.
    private ProceduralRoomTestController Source => GetComponent<ProceduralRoomTestController>();

    // Generate a corridor between a randomly selected doorway pair.
    [ContextMenu("Connect Random Pair")]
    public void ConnectRandom()
    {
        if (!Ready()) return;

        int count = Source.Pairs.Count;
        int index = UnityEngine.Random.Range(0, count);

        // Avoid selecting the same pair twice in succession where possible.
        if (count > 1 && index == lastPair) index = (index + UnityEngine.Random.Range(1, count)) % count;

        Run(false, index);
    }

    // Generate corridors for every registered doorway pair.
    [ContextMenu("Connect All Pairs")]
    public void ConnectAll()
    {
        if (Ready()) Run(true, -1);
    }

    // Ensure the corridor Tilemap is valid and safe to modify.
    private bool SafeOutput()
    {
        if (!corridorTilemap || !Source.WorldGrid || !corridorTilemap.gameObject.scene.IsValid() ||
            corridorTilemap.transform.parent != Source.WorldGrid.transform) return false;

        // Prevent accidentally painting or clearing a room Tilemap.
        foreach (var room in Source.Rooms) if (room == corridorTilemap) return false;
        return true;
    }

    // Validate the configuration before attempting corridor generation.
    private bool Ready()
    {
        // Check tile assets, grid alignment and available doorway pairs.
        if (!SafeOutput() || !corridorTile || corridorTile == Source.DoorTile || corridorTile == Source.RoomTile ||
            corridorTilemap.transform.localPosition.sqrMagnitude > 0.000001f ||
            Quaternion.Angle(corridorTilemap.transform.localRotation, Quaternion.identity) > 0.001f ||
            (corridorTilemap.transform.localScale - Vector3.one).sqrMagnitude > 0.000001f || Source.Pairs.Count == 0)
        { Debug.LogError("Shuffle rooms first and assign a dedicated, aligned corridor Tilemap and corridor tile.", this); return false; }
        return true;
    }

    // Generate the requested corridors, attempting recovery or room regeneration if necessary.
    private void Run(bool all, int index)
    {
        ClearCorridors();

        // Allow up to eight attempts to find a routable room layout.
        for (int attempt = 0; attempt < 8; attempt++)
        {
            if (!Ready()) return;

            // Select a new random pair if the previous index is no longer valid.
            if (!all && (index < 0 || index >= Source.Pairs.Count)) index = UnityEngine.Random.Range(0, Source.Pairs.Count);

            // Determine whether to route all pairs or just the selected pair.
            var selected = all ? new List<ProceduralRoomTestController.DoorPair>(Source.Pairs)
                : new List<ProceduralRoomTestController.DoorPair> { Source.Pairs[index] };

            // Replan all selected routes after any doorway shift or pair removal.
            // Each adjustment consumes a movement allowance or reduces the pair count.
            bool regenerate = false;
            while (true)
            {
                // Accumulate corridor floor cells and doorway cells separately.
                var floor = new HashSet<Vector3Int>(); var context = new HashSet<Vector3Int>();
                bool restart = false;
                ProceduralRoomTestController.DoorPair removed = null;

                // Attempt to generate a valid route for each selected pair.
                foreach (var pair in selected)
                {
                    var result = Route(pair, pair.a, pair.b);

                    if (!result.success)
                    {
                        // First attempt recovery by shifting the doorways.
                        if (TryRepair(pair)) { restart = true; break; }

                        // If recovery fails, remove the pair if the network remains connected.
                        if (Source.RemovePair(pair))
                        {
                            Debug.LogWarning("Unroutable redundant pair sealed.", this);
                            removed = pair; restart = true; break;
                        }

                        // An essential connection has failed, requiring a new room layout.
                        Debug.LogWarning("Unroutable essential pair: regenerating rooms.", this);
                        regenerate = true; break;
                    }

                    // Merge successful corridor footprints and their doorway context.
                    floor.UnionWith(result.floor); context.UnionWith(pair.a.cells); context.UnionWith(pair.b.cells);
                }

                if (regenerate) break;

                // Restart routing after any changes to the doorway network.
                if (restart)
                {
                    if (removed != null) selected.Remove(removed);

                    // Select a replacement pair if the random pair was removed.
                    if (!all && selected.Count == 0)
                    {
                        index = UnityEngine.Random.Range(0, Source.Pairs.Count);
                        selected.Add(Source.Pairs[index]);
                    }
                    continue;
                }

                // Paint the validated corridor floor and doorway context for Rule Tiles.
                foreach (var c in floor) corridorTilemap.SetTile(c, corridorTile);
                foreach (var c in context) corridorTilemap.SetTile(c, Source.DoorTile);
                corridorTilemap.RefreshAllTiles(); MarkDirty();

                // Record the last selected pair and report successful generation.
                lastPair = all ? -1 : new List<ProceduralRoomTestController.DoorPair>(Source.Pairs).IndexOf(selected[0]);
                Debug.Log($"Connected {selected.Count} pairs.", this); return;
            }

            // Generate a new room layout before attempting routing again.
            if (attempt < 7) { Source.ShuffleRooms(); index = -1; }
        }

        // Clear the failed layout if all generation attempts are exhausted.
        Source.ClearRooms();
        Debug.LogError("No routable layout found after 8 attempts.", this);
    }

    // Request a corridor route between two doorway positions.
    private CorridorGenerator.Result Route(ProceduralRoomTestController.DoorPair pair,
        ProceduralRoomTestController.Doorway a, ProceduralRoomTestController.Doorway b)
    {
        // Collect unrelated doorways to prevent the corridor from opening them.
        var other = new HashSet<Vector3Int>();
        foreach (var p in Source.Pairs) if (p != pair) { other.UnionWith(p.a.cells); other.UnionWith(p.b.cells); }

        // Request the shortest valid route at the selected corridor width.
        return CorridorGenerator.Generate(Socket(a), Socket(b), Source.GetOccupiedCells(), other,
            corridorSize, new Vector2Int(1, 1000), 20, 0, 0);
    }

    // Attempt to recover a failed connection by shifting one or both doorways.
    private bool TryRepair(ProceduralRoomTestController.DoorPair pair)
    {
        // Prioritise moving a single doorway before attempting to move both.
        for (int moves = 1; moves <= 2; moves++)
        {
            ProceduralRoomTestController.Doorway bestA = null, bestB = null;
            int best = int.MaxValue;

            // Test all combinations of doorway shifts (-1, 0 and +1).
            for (int x = -1; x <= 1; x++) for (int y = -1; y <= 1; y++)
                {
                    if (Math.Abs(x) + Math.Abs(y) != moves) continue;

                    // Request proposed doorway positions without modifying the rooms.
                    var a = Source.ProposeShift(pair.a, x); var b = Source.ProposeShift(pair.b, y);

                    // Reject invalid or out-of-range doorway proposals.
                    if (a == null || b == null || !Source.PairInRange(a, b)) continue;

                    // Test the proposed connection and retain the shortest successful route.
                    var route = Route(pair, a, b);
                    if (route.success && route.steps < best) { best = route.steps; bestA = a; bestB = b; }
                }

            // Request that the room system commits the successful doorway adjustment.
            if (bestA != null)
            {
                Source.CommitShift(pair, bestA, bestB);
                Debug.Log($"Recovered pair with {moves} doorway shift(s).", this); return true;
            }
        }

        // No valid connection could be recovered within the movement allowance.
        return false;
    }

    // Convert a room doorway into the socket format required by the corridor generator.
    private static CorridorGenerator.Socket Socket(ProceduralRoomTestController.Doorway d) =>
        new CorridorGenerator.Socket { centre = d.centre, outward = d.outward, cells = d.cells };

    // Clear all generated corridor tiles and reset the previous pair selection.
    [ContextMenu("Clear Corridors")]
    public void ClearCorridors()
    {
        if (SafeOutput()) { corridorTilemap.ClearAllTiles(); corridorTilemap.RefreshAllTiles(); MarkDirty(); }
        lastPair = -1;
    }

    // Mark the scene as modified so editor-generated corridors can be saved.
    private void MarkDirty()
    {
#if UNITY_EDITOR
        if (!Application.isPlaying) UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(gameObject.scene);
#endif
    }
}