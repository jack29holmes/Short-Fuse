using UnityEngine;
using UnityEngine.Tilemaps;

[CreateAssetMenu(
    fileName = "ConnectedRuleTile",
    menuName = "Tiles/Connected Rule Tile")]
public class ConnectedRuleTile : RuleTile
{
    [Tooltip("Other tiles that should be treated as this tile.")]
    public TileBase[] connectedTiles;

    public override bool RuleMatch(int neighbor, TileBase tile) // Override the room rule tile if the tile is a door tile
    {
        if (tile != null && connectedTiles != null)
        {
            foreach (TileBase connectedTile in connectedTiles)
            {
                if (tile == connectedTile)
                {
                    tile = this;
                    break;
                }
            }
        }

        return base.RuleMatch(neighbor, tile);
    }
}