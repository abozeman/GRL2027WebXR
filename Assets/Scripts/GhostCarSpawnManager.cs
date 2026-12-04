using Assets.Scripts.Cars;
using Fusion;

public class GhostCarSpawnManager : NetworkBehaviour
{
    public int _levelId;
    public int _colorId;
    public string _vid;

    private CarDataNetwork _carData;

    public override void Spawned()
    {
        _carData = GetComponent<CarDataNetwork>();
        SyncMetadata();
        // Hierarchy and scale are baked under RaceTrackShell1/BakedVehiclePool; do not reparent or rescale root.
    }

    public override void Render()
    {
        SyncMetadata();
    }

    private void SyncMetadata()
    {
        if (_carData == null || Object == null || !Object.IsValid || _carData.Object == null || !_carData.Object.IsValid) return;

        _levelId = _carData.LevelId;
        _colorId = _carData.ColorId;
        _vid = _carData.Vid;
    }
}
