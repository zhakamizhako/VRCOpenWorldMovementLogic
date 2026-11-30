
using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon;
using SaccFlightAndVehicles;

// ZHK Open World Movement Logic
// For use with SaccFlight 1.5 Onwards
// Dependencies:
// ZHK_UIScript - Local Player Manager
// SAV_SyncScript - Modified Syncscript for SaccFlight
// Contact: Twitter: @zzhako / Discord: ZhakamiZhako#2147
[UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]
[DefaultExecutionOrder(9)]
public class ZHK_OpenWorldMovementLogic : UdonSharpBehaviour
{
    [Tooltip("Required: The Aircraft's SAVController \n \n 必須 航空機のSAVController")]
    [InspectorName("SaccAirVehicle / SaccGroundVehicle")]public UdonBehaviour EngineControl;
    [Tooltip("Required instead of EngineControl for turrets: The Turret's SaccAAGunController \n \n タレットの場合、EngineControlの代わりに必須：タレットのSaccAAGunController")]
    public UdonBehaviour AAGunControl;
    public bool NoEngineControl;
    
    [System.NonSerialized] public  Transform Map; 
    private Transform startAreaTransform;
    [System.NonSerializedAttribute] public Vector3 AnchorCoordsPosition = Vector3.zero;
    [System.NonSerializedAttribute] public Vector3 PosSync = Vector3.zero;
    // [System.NonSerializedAttribute] public VRCPlayerApi localPlayer;
    // private Quaternion startRot;
    private Vector3 startPos;
    [System.NonSerializedAttribute] public bool AlwaysActive = false;
    [Tooltip("Required: Your Scene's  ZHK_UIScript Gameobject. \n \n 必須 あなたのシーンのZHK_UIScript Gameobject。")]
    public ZHK_UIScript UIScript;
    [Tooltip("Required: Your Aircraft's Parent GameObject. \n \n 必須 自機の親GameObject。")]
    public Transform targetParent;
    [Tooltip("Required: Your Scene's Target Parent Object \n \n 必須 シーンのターゲット親オブジェクト")]
    public Transform originalParent;
    [System.NonSerializedAttribute] public bool moved = false;
    
    [Tooltip("Required: Vehicle's Sync Script. \n \n 必須 車両のSync Script。")]
    public SAV_SyncScript_OWML SaccSync;

    private SaccEntity Entity;
    private SaccAirVehicle SAV;
    private SaccGroundVehicle SGV;
    private SaccSeaVehicle SSV;
    [System.NonSerializedAttribute] public bool Piloting = false;
    [System.NonSerializedAttribute] public bool Passenger = false;
    
    [Tooltip("Required: Vehicle's Rigid Body \n \n 必須 車両のRigidBody ")]
    public Rigidbody VehicleRigidBody;
    public float respawnHeight = 1.8f;

    // Resolves the entity reference from either EngineControl (planes/ground/sea vehicles)
    // or AAGunControl (turrets), since turrets don't have an EngineControl assigned.
    private SaccEntity GetEntityControl()
    {
        if (EngineControl != null) return (SaccEntity)EngineControl.GetProgramVariable("EntityControl");
        if (AAGunControl != null) return (SaccEntity)AAGunControl.GetProgramVariable("EntityControl");
        return null;
    }

    // Same idea as GetEntityControl, but returns the generic control reference itself,
    // for things like UIScript.PlayerAircraft that just need *a* vehicle/turret reference.
    private UdonBehaviour GetControl()
    {
        if (EngineControl != null) return EngineControl;
        return AAGunControl;
    }

    public void Start()
    {
        Entity = GetEntityControl();
        if (Entity == null)
        {
            Debug.LogError("[ZHK_OWML] No EngineControl or AAGunControl assigned. THIS SCRIPT WILL NOT WORK WITHOUT ONE OF THEM.", this);
            gameObject.SetActive(false);
            return;
        }
        GameObject xx = VRCInstantiate(UIScript.EmptyTransform.gameObject);
        startAreaTransform = xx.transform;
        Vector3 pos = Entity.transform.position;
        startAreaTransform.position = new Vector3(pos.x, pos.y + respawnHeight, pos.z);
        startAreaTransform.parent = originalParent;

        if (EngineControl != null)
        {
            SAV = EngineControl.gameObject.GetComponent<SaccAirVehicle>();
            SGV = EngineControl.gameObject.GetComponent<SaccGroundVehicle>();
            SSV = EngineControl.gameObject.GetComponent<SaccSeaVehicle>();
        }

        // Debug.Log(UIScript, UIScript);
        // Debug.Log(UIScript.Map, UIScript.Map);
            if (UIScript.Map != null)
            {
                Map = UIScript.Map;
            }
            else
            {
                Debug.LogError("[ZHK_OWML] MAP NOT FOUND. THIS SCRIPT WILL NOT WORK WITHOUT IT.", this);
                gameObject.SetActive(false);
            }

            if (Networking.LocalPlayer == null && UIScript.DisableVehiclesUponUpload ) // Disable the gameobjects when uploading cause extreme lag. really. 
            {
                Entity.gameObject.SetActive(false);
            }
    }

    public void SFEXT_L_EntityStart()
    {
        if (EngineControl != null)
        {
            SAV = EngineControl.gameObject.GetComponent<SaccAirVehicle>();
            SGV = EngineControl.gameObject.GetComponent<SaccGroundVehicle>();
            SSV = EngineControl.gameObject.GetComponent<SaccSeaVehicle>();
        }

        if (UIScript.Map != null)
        {
            Map = UIScript.Map;
        }
        else
        {
            Debug.LogError("[ZHK_OWML] MAP NOT FOUND. THIS SCRIPT WILL NOT WORK WITHOUT IT.", this);
            gameObject.SetActive(false);
        }
        
        gameObject.SetActive(true);
        Entity = GetEntityControl();
        // Turrets (AAGunControl) have no VehicleRigidbody - keep whatever was assigned in the inspector, if anything.
        if (EngineControl != null) VehicleRigidBody = (Rigidbody)EngineControl.GetProgramVariable("VehicleRigidbody");

        // localPlayer = Networking.LocalPlayer;
        AnchorCoordsPosition = Entity.transform.position;
        startPos = Entity.transform.position;
        originalParent = Entity.transform.parent;
        PosSync = -Map.transform.position + AnchorCoordsPosition;
        
        if(SAV) SAV.UseAtmospherePositionOffset = UIScript.UseAtmosphere;
    }

    // public void SFEXT_O_RespawnButton()
    // {
    //     CallForRespawn();
    // }

    // public void SFEXT_G_ReAppear()
    // {
    //     CallForRespawn();
    // }

    public void SFEXT_O_MoveToSpawn()
    {
        CallForRespawn();
    }

    public void SFEXT_O_PilotEnter()
    {
        AnchorCoordsPosition = Entity.transform.position;
        PosSync = -Map.transform.position + AnchorCoordsPosition;
        startPos = Entity.transform.position;
        originalParent = Entity.transform.parent;

        Piloting = true;
        
        RequestSerialization();
        movePersonToOWML();
    }

    public void SFEXT_O_PilotExit()
    {
        Piloting = false;
        exitPersonOWML();
    }

    public void SFEXT_G_PilotExit()
    {
        if (AlwaysActive && UIScript.OWML==this)
        {
            UIScript.OWML = null;
            UIScript.PlayerAircraft = null;
            Entity.transform.SetParent(originalParent);
            
            exitPersonOWML();
        }
    }
    public void SFEXT_P_PassengerEnter()
    {
        Passenger = true;
        // walkingMode = false;
        movePersonToOWML();
    }

    public void SFEXT_P_PassengerExit()
    {
        Passenger = false;
        PassengerExit();
    }
    
    public void EnableScript()
    {
        if (Piloting)
        {
            AnchorCoordsPosition = Entity.transform.position;
            PosSync = -Map.transform.position + AnchorCoordsPosition;
            startPos = Entity.transform.position;
            originalParent = Entity.transform.parent;
        }
    }

    public void CallForRespawn()
    {
        AnchorCoordsPosition = startPos;
        bool Occupied = EngineControl != null && (bool) EngineControl.GetProgramVariable("Occupied");
        // bool dead = Entity.dead;
        if (Networking.IsOwner(gameObject) &&  !Occupied )
        {
            Entity.transform.position = startAreaTransform.position;
            if(SAV!=null) SAV.AtmospherePositionOffset = 0f;
        }
    }
    
    void Update()
    {
        if (Entity == null)
        {
            Entity = GetEntityControl();
        }
        // if (EngineControl != null) MovementLogic();
    }

    void FixedUpdate(){
        if (EngineControl != null || AAGunControl != null) MovementLogic();
    }

    public void movePersonToOWML()
    {
        if (UIScript != null && UIScript.PlayerAircraft == null)
        {
            UIScript.PlayerAircraft = GetControl();
            UIScript.OWML = this;
            if(UIScript.stationObject!=null) UIScript.stationObject.inVehicle = true;
        }
    }

    public void exitPersonOWML()
    {
        if (UIScript != null && UIScript.PlayerAircraft != null)
        {
            UIScript.PlayerAircraft = null;
            UIScript.OWML = null;
            
            Debug.Log("EXIIIIT");
            Entity.transform.SetParent(originalParent);
            moved = false;
            
            if(UIScript.stationObject!=null) UIScript.stationObject.inVehicle = false;
        }
    }
    
    public void PassengerExit()
    {
        // if (/*AlwaysActive && */UIScript.PlayerAircraft.GetComponent<SaccAirVehicle>().Occupied)
        // {
        //     walkingMode = true;
        // }
        if (UIScript != null && UIScript.PlayerAircraft != null/* && !AlwaysActive*/)
        {
            Passenger = false;
            UIScript.PlayerAircraft = null;
            UIScript.OWML = null;
            
            Debug.Log("EXIIIIT");
            Entity.transform.SetParent(originalParent);
            moved = false;
        }
    }

    void MovementLogic()
    {
        if (Map !=null)
        {
            if (Networking.IsOwner(gameObject) && !Piloting)
            {
                // Needed to 'send' coordinates even if nobody is piloting. 
                PosSync = (-Map.transform.position + Entity.transform.position);
            }
            
            if (Piloting || Passenger /*|| AlwaysActive*/) // Always Active is not working properly at the moment.
            {
                if (!moved) // Transfer to the target parent
                {
                    targetParent.position = AnchorCoordsPosition;
                    Entity.transform.SetParent(targetParent);
                    moved = true;
                    UIScript.OWML = this;
                    UIScript.PlayerAircraft = GetControl();
                }

                //Move by chunks
                var dist = Vector3.Distance(AnchorCoordsPosition, Entity.transform.position);
                if (dist > (UIScript.ChunkDistance) /*|| walkingMode*/){ //If more than set chunk distance
                    AnchorCoordsPosition = Entity.transform.position;
                    // Setting transform.position directly on a GameObject with a live Rigidbody (rather than
                    // going through the Rigidbody API) can let physics misread the teleport as sudden motion,
                    // corrupting velocity for a frame (e.g. FloatScript's buoyancy reading a bogus velocity
                    // right as the chunk shift happens). Save and reassert the real velocity across the jump.
                    Vector3 savedVelocity = Vector3.zero;
                    Vector3 savedAngularVelocity = Vector3.zero;
                    if (VehicleRigidBody != null)
                    {
                        savedVelocity = VehicleRigidBody.velocity;
                        savedAngularVelocity = VehicleRigidBody.angularVelocity;
                    }
                    Entity.transform.position = Vector3.zero;
                    if (VehicleRigidBody != null)
                    {
                        VehicleRigidBody.velocity = savedVelocity;
                        VehicleRigidBody.angularVelocity = savedAngularVelocity;
                    }
                    Map.transform.position = Map.position - AnchorCoordsPosition;
                    //Call chunk update to update every aircraft other than yours based on the offset when entering a chunk
                    UIScript.doChunkUpdate(AnchorCoordsPosition);
                }
                //Synchronize to SAV_SyncScript
                if(Piloting || (AlwaysActive && Networking.IsOwner(gameObject))) PosSync = (-Map.transform.position + Entity.transform.position);
                
                
                //Atmosphere binding
                if (SAV != null)
                {
                    if(UIScript.UseAtmosphere) SAV.AtmospherePositionOffset = (-Map.transform.position.y + Entity.transform.position.y);   
                }
            }
        }
    }
}

