using Assets.GRL.Scripts.Player;
using Assets.Scripts.Cars;
using Fusion;

public class SimulatedCarSpawnManager : NetworkBehaviour
{
    public int _levelId;
    public int _colorId;
    public string _vid;

    private CarDataNetwork _carData;

    public override void Spawned()
    {
        var inputManager = GetComponent<CarInputManagerLive>();
        var inputProvider = GetComponent<PlayerInputProvider>();
        _carData = GetComponent<CarDataNetwork>();

        SyncMetadata();

        if (inputManager != null) inputManager.enabled = false;
        if (inputProvider != null) inputProvider.enabled = true;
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
