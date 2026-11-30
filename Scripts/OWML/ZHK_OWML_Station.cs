
using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Common.Interfaces;

// ZHK Player Station
// Per station / player synchronization script for ZHK_OpenWorldMovementLogic
// For use with SaccFlight 1.5 Onwards & ZHK_OpenWorldMovementLogic
// Dependencies:
// ZHK_UIScript - Local Player Manager
// ZHK_OWML_Player - Global Player Manager script
// Contact: Twitter: @zzhako / Discord: ZhakamiZhako#2147

// TODO: Further Optimization & smoother player movement
[UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]

public class ZHK_OWML_Station : UdonSharpBehaviour
{
[VRC.Udon.Serialization.OdinSerializer.OdinSerialize] /* UdonSharp auto-upgrade: serialization */     public VRCPlayerApi Player;
    [Tooltip("Required: Your Scene's UI Script / 必須 あなたのシーンのUIスクリプト")]
    public ZHK_UIScript UIScript;
    [Tooltip("A mesh or gameobject that's an indicator to let you know that this player's station is working or not. You may replace it with something else. \n \n " +
             "このプレイヤーのステーションが機能しているかどうかを知らせるためのインジケータとなるメッシュやゲームオブジェクトです。他のものに置き換えてもよい。")]
    public GameObject IndicatorDebug;
    
    [Tooltip("This station's VRCStation. Best to set this up on this very same gameobject. " +
             "\n \n このステーションのVRCStationです。この全く同じゲームオブジェクトに設定するのがベストです。")]
    public VRCStation stationObject;
    
    [System.NonSerializedAttribute] [UdonSynced] public Vector3 CurrentPlayerPosition = Vector3.zero;
    [System.NonSerializedAttribute] [UdonSynced] public Quaternion CurrentPlayerRotation;
    // Sent alongside position so remote clients can dead-reckon between updates instead of just chasing
    // the last snapshot - same idea as SAV_SyncScript_OWML's vehicle extrapolation, simplified (no
    // acceleration term - walking speed changes slowly enough that velocity alone reads as smooth).
    [System.NonSerializedAttribute] [UdonSynced] public Vector3 CurrentPlayerVelocity = Vector3.zero;
    [System.NonSerializedAttribute] [UdonSynced] private double O_UpdateTime;
    private double O_LastUpdateTime = -1;
    private double L_UpdateTime;
    private Vector3 L_ExtrapolationOrigin;
    private Vector3 L_ExtrapolationVelocity;

    // Smooth clock: GetServerTimeInSeconds() is coarse and gets corrected in steps, so reading it every frame makes
    // the extrapolation jitter. Anchor it once and advance with Time.time instead (same as SAV_SyncScript_OWML).
    private double StartupServerTime;
    private float StartupLocalTime;

    // Remote smoothing. Everything is kept map-relative so a local chunk shift (Map jump) can't make players streak.
    private Vector3 L_VisualLocal;       // where the remote player is drawn, map-relative
    private Vector3 L_ErrorOffset;       // visual - prediction at the moment a new update arrived; decays to zero
    private bool L_Initialized = false;  // first update after (re)assignment snaps instead of blending
    private float L_Ping;                // seconds the last update was in flight
    // Max time to dead-reckon past the last update. The sender mirrors this, so a player moving in a straight line
    // still gets a refresh about this often, and a lost/late update can't run the prediction off forever.
    private const float MaxExtrapolationTime = 0.5f;
    private const float ErrorDecayRate = 10f;       // 1/s - correction blends out with a ~0.1s time constant
    private const float RotationSmoothRate = 10f;   // 1/s
    private const float SnapDistance = 10f;         // m - larger errors (respawn, teleport) snap instead of sliding

    // Send-on-change: only send when receivers' dead-reckoning would be noticeably wrong.
    private Vector3 S_SentPosition;
    private Vector3 S_SentVelocity;
    private Quaternion S_SentRotation = Quaternion.identity;
    private bool S_HasSent = false;
    private const float SendPositionError = 0.05f;  // m - drift between actual and what receivers predict
    private const float SendVelocityChange = 0.25f; // m/s - start/stop/turn/jump
    private const float SendRotationChange = 5f;    // degrees
    [System.NonSerializedAttribute] [UdonSynced, FieldChangeCallback(nameof(inVehicle))] public bool _inVehicle = false;
    [System.NonSerializedAttribute] [UdonSynced, FieldChangeCallback((nameof(PlayerID)))] public int _PlayerID = -1;
    private float timerPlayerUpdate = 0f;
    private float distanceFromCenter = 0f;

    private Vector3 PlayerPosition = Vector3.zero;
    private Vector3 TemporaryVelocity = Vector3.zero;
    private bool nextFrame = false;

    private float timeoutTimer = 0f;
    private bool force = false;
    public int PlayerID
    {
        set
        {
            _PlayerID = value;
            if(Networking.LocalPlayer.playerId!=value && value!=-1 && IndicatorDebug!=null && UIScript.showDebugPlayerPos){ IndicatorDebug.SetActive(true); }
            else
            {
                if(IndicatorDebug!=null) IndicatorDebug.SetActive(false);
            }
        }
        get => _PlayerID;
    }
    [HideInInspector]public bool isMe = false;
[VRC.Udon.Serialization.OdinSerializer.OdinSerialize] /* UdonSharp auto-upgrade: serialization */     public VRCPlayerApi LocalPlayer;
    [HideInInspector]public bool playerSet = false;

    public bool inVehicle
    {
        set
        {
            _inVehicle = value;
            Debug.Log("In vehicle Called "+ value, this);
            if (Networking.IsOwner(gameObject) && UIScript.stationObject == this)
            {
                if (!value)
                {
                    stationObject.transform.position = Networking.LocalPlayer.GetPosition();
                    stationObject.PlayerMobility = VRCStation.Mobility.Mobile;
                    stationObject.UseStation(Networking.LocalPlayer);
                }
            }

        }
        get => _inVehicle;
    }
    [Tooltip("Required: Your Scene's OWML PlayerController Gameobject. \n \n 必須 シーンの OWML PlayerController Gameobject。")]
    public ZHK_OWML_Player OWML_Player;
    void Start()
    {
        UIScript = OWML_Player.UIScript;
        transform.position = Vector3.zero;
        stationObject.PlayerMobility = VRCStation.Mobility.Mobile;
        // stationObject.disableStationExit = true;
        LocalPlayer = Networking.LocalPlayer;
        ResetSyncTimes();
    }

    public void ResetSyncTimes()
    {
        StartupServerTime = Networking.GetServerTimeInSeconds();
        StartupLocalTime = Time.time;
    }

    private double SyncTime()
    {
        return StartupServerTime + (double)(Time.time - StartupLocalTime);
    }

    // Forces the next received update to snap and the next local update to send (station changed hands / respawn).
    private void ResetSyncState()
    {
        L_Initialized = false;
        L_ErrorOffset = Vector3.zero;
        S_HasSent = false;
    }

    // Called by ZHK_UIScript.doChunkUpdate right after Map moves, so remote players are placed in the new frame
    // immediately instead of one frame late (this station's Update may already have run this frame).
    public void ApplyVisualPosition()
    {
        if (isMe || !L_Initialized || stationObject == null) { return; }
        stationObject.transform.position = UIScript.Map.position + L_VisualLocal;
    }

    public void register(VRCPlayerApi z)
    {
        Debug.Log("[OWML Station -"+gameObject.name+"] Register Called.");
        if (z.playerId == Networking.LocalPlayer.playerId && UIScript.stationObject != null && UIScript.stationObject != this)
        {
            Debug.Log("Person has Station Object in UIScript "+gameObject.name);
            Debug.Log("Aborting Assignment on station " +gameObject.name+" due to a duplicate risk");
            return;
        }
        // force = false;
        // Start stuff
        // UIScript = OWML_Player.UIScript;
        // transform.position = Vector3.zero;
        // stationObject.PlayerMobility = VRCStation.Mobility.Mobile;
        // // stationObject.disableStationExit = true;
        LocalPlayer = Networking.LocalPlayer;
        // //
        
        Debug.Log("Player REGISTER RECEIVED:" + z.displayName);
        ResetSyncState();
        Player = z;
        if (Player == Networking.LocalPlayer || Player.isLocal)
        {
            isMe = true;
            Player = Networking.LocalPlayer;
        }
        else
        {
            isMe = false;
            Player = z; // <---- This is local only, but will be assigned once the other player 'acknowledges' it
        }

        PlayerID = z.playerId;
        RequestSerialization();

        if (!isMe)
        {
            gameObject.SetActive(true);
            Networking.SetOwner(z, gameObject);//transfer this chair to the other player.
            // SendCustomNetworkEvent(NetworkEventTarget.Owner, nameof(forceRegister));
            // SendCustomNetworkEvent(NetworkEventTarget.All, nameof(broadcastRefreshSeat));
        }
        
        if (isMe) // same as onOwnership transferred but locally. 
        {
            gameObject.SetActive(true);
            UIScript.stationObject = this;
            isMe = true;
            PlayerID = Networking.LocalPlayer.playerId;
            RequestSerialization();
            SendCustomEventDelayedSeconds(nameof(useSeat),2);
            SendCustomNetworkEvent(NetworkEventTarget.All, nameof(broadcastRegistered));
        }
    }

    public void forceRegister()
    {
        Debug.Log("[OWML Station -"+gameObject.name+"] Force Register Called.");
        Debug.Log("Force Register Received -"+Networking.LocalPlayer.playerId);
        // force = true;
        register(Networking.LocalPlayer);
    }

    public void broadcastRegistered()
    {
        Debug.Log("[OWML Station -"+gameObject.name+"] Registered Broadcast called.");
        Debug.Log(gameObject.name +" registered for "+ PlayerID);
        gameObject.SetActive(true);
        
    }
    public void unregister()
    {
        Debug.Log("UNREGISTERING" + PlayerID);
        inVehicle = false;
        CurrentPlayerPosition = Vector3.zero;
        ResetSyncState();
        Player = null;
        PlayerID = -1;
        playerSet = false;

        if(Networking.IsOwner(gameObject))
        {
            RequestSerialization(); 
            SendCustomNetworkEvent(NetworkEventTarget.All, nameof(publicUnregister));
            SendCustomEventDelayedSeconds(nameof(delaySetOwner), 2);
            SendCustomEventDelayedSeconds(nameof(delayDisable), 3);
        }
    }

    public void delayDisable()
    {
        Debug.Log("[OWML Station -"+gameObject.name+"] Disabling Object...");
        gameObject.SetActive(false);
    }

    public void delaySetOwner()
    {
        Debug.Log("[OWML STATION-"+gameObject.name+"]Returning Object to Player Manager Owner");
        Networking.SetOwner(Networking.GetOwner(OWML_Player.gameObject), gameObject);
    }
    public void publicUnregister()
    {
        Debug.Log("[OWML Station -"+gameObject.name+"] Public Unregister called.");
        inVehicle = false;
        CurrentPlayerPosition = Vector3.zero;
        ResetSyncState();
        Player = null;
        PlayerID = -1;
        playerSet = false;
        SendCustomEventDelayedSeconds(nameof(delayDisable), 3);
        // gameObject.SetActive(false);
    }

    public override void OnDeserialization()
    {
        // Only the owner's client sends updates, so ignore our own loopback and genuinely-unchanged resends.
        if (isMe || O_UpdateTime == O_LastUpdateTime) { return; }
        O_LastUpdateTime = O_UpdateTime;
        L_UpdateTime = SyncTime();
        // Ping-compensate: the packet was already this far in flight when it arrived, so extrapolation counts from
        // the send time, not the receive time. Clamped: a late joiner receives the last resting state, which may be minutes old.
        L_Ping = Mathf.Clamp((float)(L_UpdateTime - O_UpdateTime), 0f, MaxExtrapolationTime);
        L_ExtrapolationOrigin = CurrentPlayerPosition;
        L_ExtrapolationVelocity = CurrentPlayerVelocity;
        Vector3 predictedNow = L_ExtrapolationOrigin + (L_ExtrapolationVelocity * L_Ping);

        // Instead of jumping to the new prediction, carry the difference over as an offset that fades out in Update.
        if (L_Initialized && Vector3.Distance(L_VisualLocal, predictedNow) < SnapDistance)
        {
            L_ErrorOffset = L_VisualLocal - predictedNow;
        }
        else
        {
            L_ErrorOffset = Vector3.zero;
            L_VisualLocal = predictedNow;
            if (stationObject != null) { stationObject.transform.rotation = CurrentPlayerRotation; }
            L_Initialized = true;
        }
    }

    public override void OnPlayerRespawn(VRCPlayerApi player)
    {
        if (Networking.IsOwner(gameObject) && UIScript.stationObject == this)
        {
            inVehicle = false;
            PlayerID = Networking.LocalPlayer.playerId; // force replacing it.
            S_HasSent = false; // respawn is a teleport - send the new position right away
            RequestSerialization();
            useSeat(); // Ey, quick fix
        }
    }

    public override void OnOwnershipTransferred(VRCPlayerApi player)
    {
        Debug.Log("!!!!!!!! ON OWNERSHIP TRANSFERRED CALL");
        if (PlayerID != -1)//after assigned the playerid has been synced to every player
            Player = VRCPlayerApi.GetPlayerById(PlayerID);
        //Player = Networking.GetOwner(gameObject);
        if (player.isLocal)
        {
            if (UIScript.stationObject == null)
            {
                Debug.Log("OnOwnershipcall IN!");
                gameObject.SetActive(true);
                UIScript.stationObject = this;
                isMe = true;
                Player = Networking.LocalPlayer;
                PlayerID = Networking.LocalPlayer.playerId;
                register(player);
                RequestSerialization();
                SendCustomEventDelayedSeconds(nameof(useSeat),2);   
            }
            else
            {
                unregister();
                // OWML_Player.sort(PlayerID);
            }
        }
        //Rule: UIScript.stationObject is YOUR station. If there's an ownership transfer, probably means that someone got disconnected.
        if(player.isLocal && UIScript.stationObject!=null){ // Probably what happened is someone disconnected and the player stuff wasn't even unregistered
            unregister();
            // OWML_Player.sort(PlayerID);
        }
    }

    public void broadcastOwnershipRecheck()
    {
        SendCustomNetworkEvent(NetworkEventTarget.All, nameof(OwnershipRecheck));
    }

    public void OwnershipRecheck()
    {
        Debug.Log("[OWML Station -"+gameObject.name+"] Ownership Recheck Called.");
        Debug.Log("Player ID:" + Networking.LocalPlayer.playerId + "- Ownership recheck : HAS STATION:"+(UIScript.stationObject? "Yes" : "No"+ "And do I own it? "+ (Networking.IsOwner(gameObject))));
        gameObject.SetActive(true);
        if (UIScript.stationObject == null && Networking.IsOwner(gameObject))
        {
            register(Networking.LocalPlayer);
        }
    }

    public void broadcastRefreshSeat()
    {
        Debug.Log("[OWML Station -"+gameObject.name+"] Broadcast Refresh Seat Called");
        SendCustomEventDelayedSeconds(nameof(refreshSeat),4);
    }
    public void refreshSeat()
    {
        gameObject.SetActive(true);
        timeoutTimer = 0;
    }
    public void useSeat()
    {
        if(Player == Networking.LocalPlayer)
        {
            TemporaryVelocity = Networking.LocalPlayer.GetVelocity();
            stationObject.PlayerMobility = VRCStation.Mobility.Mobile;
            stationObject.UseStation(Networking.LocalPlayer);
        }
    }

    public override void OnStationEntered(VRCPlayerApi player) // station enter logic
    {
        Debug.Log(player.displayName +" -- Player Sync mode");
        if (!player.isLocal)
        {
            stationObject.PlayerMobility = VRCStation.Mobility.Immobilize; // locally set the station to immobilize, disabling this player's movement on that station locally
        }

        if (player.isLocal)
        {
            stationObject.PlayerMobility = VRCStation.Mobility.Mobile;
            Networking.LocalPlayer.SetVelocity(TemporaryVelocity);
        }
    }

    public override void OnPlayerLeft(VRCPlayerApi player)
    {
        if (player == Player && Networking.IsOwner(gameObject) && UIScript.stationObject != this)
        {
            unregister();
        }
    }

    public override void OnStationExited(VRCPlayerApi player)
    {
        Debug.Log(player.displayName+ " Entered a vehicle or something else.");
        stationObject.PlayerMobility = VRCStation.Mobility.Mobile;
        //Do something over here if in case player has been using another seat.
    }

    public void checkIfPlayerPresent() // function call to 'synchronize' the player that's not in a station locally
    {
        Debug.Log("[OWML Station -"+gameObject.name+"] Check Player if Present Called.");
        if (Player != null && PlayerID != -1 && !inVehicle)
        {
            // stationObject.PlayerMobility = VRCStation.Mobility.Mobile;
            SendCustomNetworkEvent(NetworkEventTarget.Owner, nameof(checkOwner));
            playerSet = true;
        }
    }

    public void checkOwner() // function call to 'synchronize' the player that's not in a station, broadcasts to the owner that he has to be in one.
    {
        Debug.Log("[OWML Station -"+gameObject.name+"] Checking Owner Called.");
        if (Networking.IsOwner(gameObject) && UIScript.stationObject==this)
        {
            if(Player==null)  Player = Networking.LocalPlayer;
            stationObject.transform.position = Player.GetPosition();
            stationObject.transform.rotation = Player.GetRotation();
            Debug.Log("Resynchronize Call received for station "+gameObject.name +" of player:"+ Player.playerId + " for station player id:"+ PlayerID);
            TemporaryVelocity = Networking.LocalPlayer.GetVelocity();
            nextFrame = false;
            IndicatorDebug.SetActive(false); // A just in case wtf shit of the hell 
            if(!inVehicle) SendCustomNetworkEvent(NetworkEventTarget.All, nameof(useSeat));   
        }
    }
    
    void Update()
    {
        // Time.time stalls relative to the server clock on hitches - re-anchor (same as SAV_SyncScript_OWML).
        if (Time.deltaTime > .099f) { ResetSyncTimes(); }
        if (UIScript.showDebugPlayerPos)
        {
            if(!IndicatorDebug.activeSelf)IndicatorDebug.SetActive(true);
        }
        else
        {
            if(IndicatorDebug.activeSelf)IndicatorDebug.SetActive(false);
        }
        if (PlayerID == -1 && UIScript.stationObject != this)
        {
            timeoutTimer = timeoutTimer + Time.deltaTime;

            if (timeoutTimer > UIScript.StationTimeout)
            {
                Debug.Log("Deactivating: "+gameObject.name + " due to timeout.");
                timeoutTimer = 0;
                gameObject.SetActive(false);
            }
        }
        // if (Networking.IsOwner(gameObject) && UIScript.stationObject!=this)
        // {
        //     unregister();
        // }

        if (PlayerID != -1 || UIScript.stationObject==this)
        {
            if (UIScript.stationObject == this && PlayerID==-1)
            {
                Debug.Log("Attempting to update PlayerID...");
                PlayerID = Networking.LocalPlayer.playerId;
                RequestSerialization();
                SendCustomEventDelayedSeconds(nameof(useSeat),1);
                playerSet = true;
                IndicatorDebug.SetActive(false);
            }
            if (isMe)
            {
                if (Player != Networking.LocalPlayer)
                {
                    Debug.Log("Replacing PlayerID");
                    Player = Networking.LocalPlayer;
                    PlayerID = Networking.LocalPlayer.playerId;
                    IndicatorDebug.SetActive(false);
                    RequestSerialization();
                }
                if (!nextFrame && !inVehicle)
                {
                    nextFrame = true;
                    SendCustomNetworkEvent(NetworkEventTarget.All, nameof(useSeat));
                }
                if (UIScript.PlayerAircraft != null && !inVehicle)
                {
                    inVehicle = true;
                    RequestSerialization();
                }

                if (inVehicle && UIScript.PlayerAircraft == null)
                {
                    inVehicle = false;  
                    RequestSerialization();
                }
                
                if ((!inVehicle || UIScript.syncEvenInVehicle))
                {
                    PlayerPosition = Networking.LocalPlayer.GetPosition();
                    // PlayerUpdateRate is now the minimum interval between sends; within that, only send when
                    // receivers' dead-reckoning (last sent pos + vel * t) would visibly diverge from the real player.
                    // Standing still / walking straight sends little or nothing; starts, stops, turns and jumps go out immediately.
                    if (timerPlayerUpdate >= UIScript.PlayerUpdateRate && !Networking.IsClogged)
                    {
                        Vector3 pos = -UIScript.Map.position + PlayerPosition;
                        Quaternion rot = Networking.LocalPlayer.GetRotation();
                        Vector3 vel = Networking.LocalPlayer.GetVelocity();
                        double now = SyncTime();

                        bool send = !S_HasSent;
                        if (!send)
                        {
                            // Mirror the receiver's prediction (same clamp) to know what they're currently showing.
                            float sinceSent = Mathf.Min((float)(now - O_UpdateTime), MaxExtrapolationTime);
                            Vector3 predicted = S_SentPosition + (S_SentVelocity * sinceSent);
                            send = Vector3.Distance(pos, predicted) > SendPositionError
                                   || Vector3.Distance(vel, S_SentVelocity) > SendVelocityChange
                                   || Quaternion.Angle(rot, S_SentRotation) > SendRotationChange;
                        }

                        if (send)
                        {
                            CurrentPlayerPosition = pos;
                            // stationObject.transform.position = PlayerPosition; //<-- StationObject syncing 'calling it a day'
                            // CurrentPlayerPosition = stationObject.transform.localPosition;//<-- StationObject syncing 'calling it a day'
                            CurrentPlayerRotation = rot;
                            CurrentPlayerVelocity = vel;
                            O_UpdateTime = now;
                            RequestSerialization();
                            S_SentPosition = pos;
                            S_SentVelocity = vel;
                            S_SentRotation = rot;
                            S_HasSent = true;
                            timerPlayerUpdate = 0f;
                        }
                    }
                }
                
                if (!inVehicle && UIScript.allowPlayerOWML) // Player Teleport MUST NOT BE CALLED WHILE FLYING! 
                {
                    if (Vector3.Distance(PlayerPosition, Vector3.zero) > UIScript.ChunkDistance)
                    {
                        var tempAnchor = PlayerPosition;
                        UIScript.Map.position = UIScript.Map.position - PlayerPosition;
                        TemporaryVelocity = Networking.LocalPlayer.GetVelocity();
                        Networking.LocalPlayer.TeleportTo(Vector3.zero, Networking.LocalPlayer.GetRotation());
                        UIScript.doChunkUpdate(tempAnchor);
                        nextFrame = false;
                    }
                }

                timerPlayerUpdate = timerPlayerUpdate + Time.deltaTime;
            }
            else
            {
                if (Player == null) { Player = Networking.GetOwner(gameObject); playerSet=true; }
                if (stationObject != null)
                {
                    if ((!inVehicle || UIScript.syncEvenInVehicle) && L_Initialized)
                    {
                        // Dead-reckon from the last update using the sent velocity (clamped, mirrored by the sender),
                        // plus the leftover correction from the last update fading out - no snapping when updates arrive.
                        float timeSinceSend = Mathf.Min(L_Ping + (float)(SyncTime() - L_UpdateTime), MaxExtrapolationTime);
                        Vector3 predicted = L_ExtrapolationOrigin + (L_ExtrapolationVelocity * timeSinceSend);
                        L_ErrorOffset = L_ErrorOffset * Mathf.Exp(-ErrorDecayRate * Time.deltaTime);
                        L_VisualLocal = predicted + L_ErrorOffset;
                        // Map-relative -> world only at the very end, so a local chunk shift never shows as movement.
                        stationObject.transform.position = UIScript.Map.position + L_VisualLocal;
                        stationObject.transform.rotation = Quaternion.Slerp(stationObject.transform.rotation, CurrentPlayerRotation,
                            1f - Mathf.Exp(-RotationSmoothRate * Time.deltaTime));
                    }
                }
            }
        }
    }
}

