using System;
using System.Collections.Generic;
using UnityEngine;


// Generate corridor geometry between two doorway sockets without modifying Tilemaps.
public static class CorridorGenerator
{
    // Describe the position, opening and outward direction of a doorway.
    [Serializable]
    public sealed class Socket
    {
        public Vector3Int centre, outward;
        public Vector3Int[] cells;
    }

    // Store the routing outcome, movement budget and generated corridor cells.
    [Serializable]
    public sealed class Result
    {
        public bool success;
        public string reason;
        public int width, budget, steps, minimumSteps;
        public List<Vector3Int> centreline = new List<Vector3Int>();
        public List<Vector3Int> floor = new List<Vector3Int>();
    }

    // Use cardinal movement so corridors connect by edges rather than corners.
    private static readonly Vector3Int[] Directions = {
        Vector3Int.right, Vector3Int.up, Vector3Int.left, Vector3Int.down
    };

    // Store the transition from a doorway to the full-width corridor.
    private sealed class Approach
    {
        public Vector3Int anchor;
        public HashSet<Vector3Int> floor;
        public List<Vector3Int> path; // door centre -> anchor, including the door cell
    }

    // Generate a valid corridor between two sockets within the supplied width and movement budget.
    public static Result Generate(Socket a, Socket b, HashSet<Vector3Int> rooms,
        HashSet<Vector3Int> otherDoors, int width, Vector2Int budgetRange,
        int padding, int waypointAttempts, int seed, int maxSearchCells = 250000, int maxExtraSteps = 4, float maxExtraFraction = 0.15f)
    {
        var result = new Result { width = width };
        // Validate routing parameters and doorway geometry before searching.
        if (a == null || b == null || rooms == null || otherDoors == null ||
            a.cells == null || b.cells == null || a.cells.Length != 3 || b.cells.Length != 3 ||
            rooms.Count == 0 || width < 3 || width > 5 || budgetRange.x < 1 ||
            budgetRange.y < budgetRange.x || budgetRange.y > 10000 || padding < 0 ||
            padding > 1000 || maxSearchCells < 1)
            return Fail(result, "Invalid routing inputs.");
        if (!ValidSocket(a, rooms) || !ValidSocket(b, rooms) || a.centre == b.centre)
            return Fail(result, "Invalid or overlapping doorway sockets.");
        var random = new System.Random(seed);
        var blocked = new HashSet<Vector3Int>(rooms);
        // A new corridor must not open an unrelated door. Existing corridor floors
        // are NOT obstacles. Forbid the cardinal exterior neighbours of other doors.
        foreach (var door in otherDoors)
            foreach (var d in Directions) blocked.Add(door + d);
        // Calculate the corridor brush offsets and exclude centres whose footprint would hit an obstacle.
        int low = -(width - 1) / 2;
        int high = low + width - 1;
        var forbidden = new HashSet<Vector3Int>();
        foreach (var cell in blocked)
            for (int x = low; x <= high; x++)
                for (int y = low; y <= high; y++)
                    forbidden.Add(cell - new Vector3Int(x, y, 0));

        // Find a clear transition from each doorway to the full corridor width.
        if (!TryApproach(a, blocked, forbidden, width, out var start))
            return Fail(result, "Door A has no clear doorway approach at this width.");
        if (!TryApproach(b, blocked, forbidden, width, out var end))
            return Fail(result, "Door B has no clear doorway approach at this width.");

        // Build a bounded search area around the rooms and both approach anchors.
        int minX = start.anchor.x, maxX = minX, minY = start.anchor.y, maxY = minY;
        foreach (var c in rooms) {
            minX = Math.Min(minX,c.x); maxX = Math.Max(maxX,c.x);
            minY = Math.Min(minY,c.y); maxY = Math.Max(maxY,c.y);
        }
        minX = Math.Min(minX,end.anchor.x)-padding; maxX = Math.Max(maxX,end.anchor.x)+padding;
        minY = Math.Min(minY,end.anchor.y)-padding; maxY = Math.Max(maxY,end.anchor.y)+padding;
        if (((long)maxX-minX+1)*((long)maxY-minY+1) > maxSearchCells)
            return Fail(result, "Search bounds exceed safety limit; reduce padding or room separation.");
        // Reserve movement budget for the doorway approaches before routing the main corridor.
        int approachSteps = start.path.Count + end.path.Count - 2;
        int mainLimit = budgetRange.y - approachSteps;
        if (mainLimit < 0) return Fail(result, "Budget too small for doorway approaches.");
        // Use breadth-first distance maps to find the shortest route between anchors.
        var fromA = Distances(start.anchor, forbidden, minX,maxX,minY,maxY,mainLimit);
        if (!fromA.TryGetValue(end.anchor, out int shortest))
            return Fail(result, "No route within maximum budget and search bounds at this width.");
        var fromB = Distances(end.anchor, forbidden, minX,maxX,minY,maxY,mainLimit);
        result.minimumSteps = shortest + approachSteps;
        result.budget = random.Next(Math.Max(budgetRange.x,result.minimumSteps),budgetRange.y+1);
        // The budget is a ceiling, not a length target. Limit optional detours
        // by both an absolute allowance and a fraction of the baseline.
        int extra = Math.Min(Math.Max(0,maxExtraSteps),
            Mathf.FloorToInt(result.minimumSteps * Mathf.Clamp01(maxExtraFraction)));
        int target = Math.Min(result.budget - approachSteps, shortest + extra);
        // Start with a shortest route and collect waypoints within the permitted detour length.
        var best = Descend(start.anchor,end.anchor,fromB,random);
        var candidates = new List<Vector3Int>();
        foreach (var entry in fromA)
            if (fromB.TryGetValue(entry.Key,out int second) && entry.Value+second <= target)
                candidates.Add(entry.Key);
        candidates.Sort(Compare);
        // Sample reachable waypoints; each leg follows an exact distance map.
        // Remove loops; accept the first bounded alternative, never maximise length.
        for (int i=0;i<Math.Max(0,waypointAttempts) && candidates.Count>0 && extra>0;i++)
        {
            var point = candidates[random.Next(candidates.Count)];
            var first = Descend(point,start.anchor,fromA,random);
            first.Reverse();
            var second = Descend(point,end.anchor,fromB,random);
            for (int k=1;k<second.Count;k++) first.Add(second[k]);
            var clean = RemoveLoops(first);
            if (clean.Count-1 <= target && clean.Count-1 >= shortest) { best=clean; break; }
        }
        // Combine both approaches with the full-width footprint of the main route.
        var floor = new HashSet<Vector3Int>(start.floor);
        floor.UnionWith(end.floor);
        foreach (var centre in best) Stamp(centre,width,floor);
        // Join the start approach, main route and reversed end approach.
        var fullPath = new List<Vector3Int>(start.path);
        for (int i=1;i<best.Count;i++) fullPath.Add(best[i]);
        for (int i=end.path.Count-2;i>=0;i--) fullPath.Add(end.path[i]);
        // Main route and approach may meet earlier than intended. Keep the full
        // counted route; the floor union intentionally retains junctions.
        result.steps = fullPath.Count-1;
        result.centreline = fullPath;
        // Validate the final budget, obstacle clearance and floor connectivity.
        if (result.steps > result.budget || floor.Overlaps(blocked) ||
            !ValidateFloor(floor,a,b)) return Fail(result,"Final footprint validation failed.");
        result.floor = new List<Vector3Int>(floor);
        result.floor.Sort(Compare);
        result.success = true;
        result.reason = "OK";
        return result;
    }

    // Check that the socket has a valid grid direction and belongs to occupied room cells.
    private static bool ValidSocket(Socket s, HashSet<Vector3Int> rooms)
    {
        if (s.outward.z != 0 || s.outward == Vector3Int.zero ||
            Math.Abs(s.outward.x)>1 || Math.Abs(s.outward.y)>1 || !rooms.Contains(s.centre)) return false;
        foreach(var c in s.cells) if(c.z!=0 || !rooms.Contains(c)) return false;
        return Array.IndexOf(s.cells,s.centre)>=0;
    }

    // Return the result with a failure reason.
    private static Result Fail(Result result,string reason) { result.reason=reason; return result; }
    // Sort grid cells by X first, then Y.
    private static int Compare(Vector3Int a,Vector3Int b) { int x=a.x.CompareTo(b.x); return x!=0?x:a.y.CompareTo(b.y); }
    // Add a square corridor footprint of the requested width around a centre cell.
    private static void Stamp(Vector3Int centre,int width,HashSet<Vector3Int> floor)
    {
        int low=-(width-1)/2;
        for(int x=0;x<width;x++) for(int y=0;y<width;y++)
            floor.Add(centre+new Vector3Int(x+low,y+low,0));
    }

    // Find the first valid transition from a doorway to a full-width corridor anchor.
    private static bool TryApproach(Socket door,HashSet<Vector3Int> blocked,
        HashSet<Vector3Int> forbidden,int width,out Approach approach)
    {
        approach=null;
        var n=door.outward;
        bool diagonal=n.x!=0 && n.y!=0;
        // Sweep the actual three-cell opening outward. For diagonals include both
        // cardinal intermediate steps, so no connection relies on corner contact.
        var swept=new HashSet<Vector3Int>();
        for(int step=1;step<=width+2;step++)
        {
            foreach(var c in door.cells)
            {
                AddFree(swept,blocked,c+n*step);
                if(diagonal) {
                    AddFree(swept,blocked,c+n*(step-1)+new Vector3Int(n.x,0,0));
                    AddFree(swept,blocked,c+n*(step-1)+new Vector3Int(0,n.y,0));
                }
            }
            // Test whether the full-width corridor can begin at this anchor.
            var anchor=door.centre+n*step;
            if(forbidden.Contains(anchor)) continue;
            var local=new HashSet<Vector3Int>(swept);
            Stamp(anchor,width,local);
            // Only keep cells connected to the anchor; no isolated fragments.
            var connected=Flood(anchor,local);
            // Ensure every doorway tile touches the connected approach by an edge.
            bool open=true;
            foreach(var c in door.cells) {
                bool touches=false;
                foreach(var d in Directions) if(connected.Contains(c+d)) touches=true;
                if(!touches) {open=false;break;}
            }
            if(!open) continue;
            // Find a centreline through the approach for movement-budget calculations.
            var allowed=new HashSet<Vector3Int>(connected){door.centre};
            var path=PathWithin(door.centre,anchor,allowed);
            if(path==null) continue;
            approach=new Approach{anchor=anchor,floor=connected,path=path};
            return true;
        }
        return false;
    }
    // Add a cell only if it is not blocked.
    private static void AddFree(HashSet<Vector3Int> set,HashSet<Vector3Int> blocked,Vector3Int c)
    { if(!blocked.Contains(c)) set.Add(c); }

    // Flood fill all cardinally connected cells reachable from the root.
    private static HashSet<Vector3Int> Flood(Vector3Int root,HashSet<Vector3Int> allowed)
    {
        var seen=new HashSet<Vector3Int>();
        if(!allowed.Contains(root)) return seen;
        var queue=new Queue<Vector3Int>(); seen.Add(root); queue.Enqueue(root);
        // Expand through unvisited neighbours within the allowed footprint.
        while(queue.Count>0) { var c=queue.Dequeue(); foreach(var d in Directions) {
            var next=c+d; if(allowed.Contains(next)&&seen.Add(next)) queue.Enqueue(next);
        }}
        return seen;
    }
    // Find a shortest cardinal path through a restricted set of cells using breadth-first search.
    private static List<Vector3Int> PathWithin(Vector3Int start,Vector3Int end,HashSet<Vector3Int> allowed)
    {
        // Track each visited cell and its predecessor to reconstruct the path.
        var prev=new Dictionary<Vector3Int,Vector3Int>{{start,start}};
        var q=new Queue<Vector3Int>(); q.Enqueue(start);
        // Search until the destination is reached, then trace the predecessors back to the start.
        while(q.Count>0) {var c=q.Dequeue(); if(c==end) {var path=new List<Vector3Int>{c};
            while(c!=start){c=prev[c];path.Add(c);} path.Reverse();return path;}
            foreach(var d in Directions){var next=c+d;if(allowed.Contains(next)&&!prev.ContainsKey(next)){prev.Add(next,c);q.Enqueue(next);}}
        } return null;
    }
    // Build a map of shortest movement distances from a root within the search limits.
    private static Dictionary<Vector3Int,int> Distances(Vector3Int root,HashSet<Vector3Int> forbidden,
        int minX,int maxX,int minY,int maxY,int limit)
    {
        var dist=new Dictionary<Vector3Int,int>{{root,0}};
        var q=new Queue<Vector3Int>();q.Enqueue(root);
        // Expand one step at a time, rejecting blocked, visited or out-of-bounds cells.
        while(q.Count>0){var c=q.Dequeue();int length=dist[c]+1;if(length>limit)continue;
            foreach(var d in Directions){var next=c+d;
                if(next.x<minX||next.x>maxX||next.y<minY||next.y>maxY||forbidden.Contains(next)||dist.ContainsKey(next))continue;
                dist.Add(next,length);q.Enqueue(next);
            }
        }return dist;
    }
    // Follow decreasing distances to reconstruct a shortest path to the destination.
    private static List<Vector3Int> Descend(Vector3Int start,Vector3Int end,Dictionary<Vector3Int,int> dist,System.Random random)
    {
        var path=new List<Vector3Int>{start};var c=start;
        // Randomly choose between neighbours that are exactly one step closer.
        while(c!=end){int nextDistance=dist[c]-1;var choices=new List<Vector3Int>(4);
            foreach(var d in Directions) if(dist.TryGetValue(c+d,out int value)&&value==nextDistance)choices.Add(c+d);
            c=choices[random.Next(choices.Count)];path.Add(c);
        }return path;
    }
    // Remove repeated sections of a route while preserving its remaining order.
    private static List<Vector3Int> RemoveLoops(List<Vector3Int> route)
    {
        var result=new List<Vector3Int>();var index=new Dictionary<Vector3Int,int>();
        // When a cell is revisited, discard the route segment after its previous occurrence.
        foreach(var c in route){if(index.TryGetValue(c,out int old)){for(int j=result.Count-1;j>old;j--){index.Remove(result[j]);result.RemoveAt(j);}}
            else{index.Add(c,result.Count);result.Add(c);}}
        return result;
    }
    // Check that the corridor floor and both doorway openings form one connected region.
    private static bool ValidateFloor(HashSet<Vector3Int> floor,Socket a,Socket b)
    {
        if(floor.Count==0)return false;
        var all=new HashSet<Vector3Int>(floor);all.UnionWith(a.cells);all.UnionWith(b.cells);
        // Flood from the first doorway and ensure every floor and doorway cell is reachable.
        var seen=Flood(a.centre,all);
        return seen.SetEquals(all);
    }
}
