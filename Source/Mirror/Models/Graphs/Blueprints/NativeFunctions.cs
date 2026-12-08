using System;
using System.Collections.Generic;

namespace Mirror.Models.Graphs.Blueprints;

/* The parameter names of engine functions blueprints call most.
 *
 * Bytecode passes a native function its arguments by position only, and a native function's
 * signature isn't anywhere in a game's packages, so the names a call's pins carry in the editor
 * come from here for the functions met most. Any other native call keeps its pins, coloured by
 * type, without a label. A blueprint function's own parameters are read from its package instead. */
internal static class NativeFunctions
{
    /* Pins the editor never shows: the world context a static function takes and a latent action's bookkeeping */
    public static bool IsHidden(string parameter) => parameter is "WorldContextObject" or "WorldContext" or "LatentInfo" or "__WorldContext";

    private static readonly Dictionary<string, string[]> Parameters = new(StringComparer.OrdinalIgnoreCase)
    {
        /* KismetSystemLibrary */
        ["Delay"] = ["WorldContextObject", "Duration", "LatentInfo"],
        ["RetriggerableDelay"] = ["WorldContextObject", "Duration", "LatentInfo"],
        ["DelayUntilNextTick"] = ["WorldContextObject", "LatentInfo"],
        ["IsValid"] = ["Object"],
        ["IsValidClass"] = ["Class"],
        ["PrintString"] = ["WorldContextObject", "In String", "Print to Screen", "Print to Log", "Text Color", "Duration", "Key"],
        ["PrintText"] = ["WorldContextObject", "In Text", "Print to Screen", "Print to Log", "Text Color", "Duration", "Key"],
        ["K2_SetTimer"] = ["Object", "Function Name", "Time", "Looping", "Initial Start Delay", "Initial Start Delay Variance"],
        ["K2_SetTimerDelegate"] = ["Event", "Time", "Looping", "Initial Start Delay", "Initial Start Delay Variance"],
        ["K2_SetTimerForNextTickDelegate"] = ["Event"],
        ["K2_ClearTimer"] = ["Object", "Function Name"],
        ["K2_ClearAndInvalidateTimerHandle"] = ["WorldContextObject", "Handle"],
        ["K2_ClearTimerHandle"] = ["WorldContextObject", "Handle"],
        ["K2_IsTimerActiveHandle"] = ["WorldContextObject", "Handle"],
        ["K2_PauseTimerHandle"] = ["WorldContextObject", "Handle"],
        ["K2_UnPauseTimerHandle"] = ["WorldContextObject", "Handle"],
        ["DoesImplementInterface"] = ["Test Object", "Interface"],
        ["GetDisplayName"] = ["Object"],
        ["GetObjectName"] = ["Object"],
        ["GetPathName"] = ["Object"],
        ["GetGameTimeInSeconds"] = ["WorldContextObject"],
        ["MakeLiteralBool"] = ["Value"],
        ["MakeLiteralInt"] = ["Value"],
        ["MakeLiteralFloat"] = ["Value"],
        ["MakeLiteralDouble"] = ["Value"],
        ["MakeLiteralName"] = ["Value"],
        ["MakeLiteralString"] = ["Value"],
        ["MakeLiteralText"] = ["Value"],

        /* GameplayStatics */
        ["PlaySound2D"] = ["WorldContextObject", "Sound", "Volume Multiplier", "Pitch Multiplier", "Start Time", "Concurrency Settings", "Owning Actor", "Is UISound"],
        ["SpawnSound2D"] = ["WorldContextObject", "Sound", "Volume Multiplier", "Pitch Multiplier", "Start Time", "Concurrency Settings", "Persist Across Level Transition", "Auto Destroy"],
        ["PlaySoundAtLocation"] = ["WorldContextObject", "Sound", "Location", "Rotation", "Volume Multiplier", "Pitch Multiplier", "Start Time", "Attenuation Settings", "Concurrency Settings", "Owning Actor", "Initial Params"],
        ["SpawnSoundAtLocation"] = ["WorldContextObject", "Sound", "Location", "Rotation", "Volume Multiplier", "Pitch Multiplier", "Start Time", "Attenuation Settings", "Concurrency Settings", "Auto Destroy"],
        ["SpawnSoundAttached"] = ["Sound", "Attach to Component", "Attach Point Name", "Location", "Rotation", "Location Type", "Stop when Attached to Destroyed", "Volume Multiplier", "Pitch Multiplier", "Start Time", "Attenuation Settings", "Concurrency Settings", "Auto Destroy"],
        ["SpawnEmitterAtLocation"] = ["WorldContextObject", "Emitter Template", "Location", "Rotation", "Scale", "Auto Destroy", "Pooling Method", "Auto Activate System"],
        ["SpawnEmitterAttached"] = ["Emitter Template", "Attach to Component", "Attach Point Name", "Location", "Rotation", "Scale", "Location Type", "Auto Destroy", "Pooling Method", "Auto Activate"],
        ["GetPlayerController"] = ["WorldContextObject", "Player Index"],
        ["GetPlayerPawn"] = ["WorldContextObject", "Player Index"],
        ["GetPlayerCharacter"] = ["WorldContextObject", "Player Index"],
        ["GetPlayerCameraManager"] = ["WorldContextObject", "Player Index"],
        ["GetGameMode"] = ["WorldContextObject"],
        ["GetGameState"] = ["WorldContextObject"],
        ["GetGameInstance"] = ["WorldContextObject"],
        ["GetAllActorsOfClass"] = ["WorldContextObject", "Actor Class", "Out Actors"],
        ["GetActorOfClass"] = ["WorldContextObject", "Actor Class"],
        ["ApplyDamage"] = ["Damaged Actor", "Base Damage", "Event Instigator", "Damage Causer", "Damage Type Class"],
        ["SetGlobalTimeDilation"] = ["WorldContextObject", "Time Dilation"],
        ["OpenLevel"] = ["WorldContextObject", "Level Name", "Absolute", "Options"],
        ["BeginDeferredActorSpawnFromClass"] = ["WorldContextObject", "Actor Class", "Spawn Transform", "Collision Handling Override", "Owner"],
        ["FinishSpawningActor"] = ["Actor", "Spawn Transform"],

        /* KismetMathLibrary */
        ["Not_PreBool"] = ["A"],
        ["BooleanAND"] = ["A", "B"],
        ["BooleanOR"] = ["A", "B"],
        ["BooleanXOR"] = ["A", "B"],
        ["Clamp"] = ["Value", "Min", "Max"],
        ["FClamp"] = ["Value", "Min", "Max"],
        ["Lerp"] = ["A", "B", "Alpha"],
        ["FInterpTo"] = ["Current", "Target", "Delta Time", "Interp Speed"],
        ["VInterpTo"] = ["Current", "Target", "Delta Time", "Interp Speed"],
        ["RInterpTo"] = ["Current", "Target", "Delta Time", "Interp Speed"],
        ["RandomFloatInRange"] = ["Min", "Max"],
        ["RandomIntegerInRange"] = ["Min", "Max"],
        ["RandomBoolWithWeight"] = ["Weight"],
        ["MakeVector"] = ["X", "Y", "Z"],
        ["MakeVector2D"] = ["X", "Y"],
        ["MakeRotator"] = ["Roll", "Pitch", "Yaw"],
        ["MakeTransform"] = ["Location", "Rotation", "Scale"],
        ["BreakVector"] = ["In Vec"],
        ["BreakRotator"] = ["In Rot"],
        ["BreakTransform"] = ["In Transform"],
        ["SelectFloat"] = ["A", "B", "Pick A"],
        ["SelectInt"] = ["A", "B", "Pick A"],
        ["SelectVector"] = ["A", "B", "Pick A"],
        ["SelectObject"] = ["A", "B", "Select A"],
        ["SelectString"] = ["A", "B", "Pick A"],
        ["Abs"] = ["A"],
        ["FAbs"] = ["A"],
        ["Max"] = ["A", "B"],
        ["Min"] = ["A", "B"],
        ["FMax"] = ["A", "B"],
        ["FMin"] = ["A", "B"],
        ["MapRangeClamped"] = ["Value", "In Range A", "In Range B", "Out Range A", "Out Range B"],
        ["MapRangeUnclamped"] = ["Value", "In Range A", "In Range B", "Out Range A", "Out Range B"],
        ["NormalizeToRange"] = ["Value", "Range Min", "Range Max"],
        ["VSize"] = ["A"],
        ["Normal"] = ["A", "Tolerance"],
        ["Vector_Distance"] = ["V1", "V2"],
        ["GetForwardVector"] = ["In Rot"],
        ["GetRightVector"] = ["In Rot"],
        ["GetUpVector"] = ["In Rot"],
        ["FindLookAtRotation"] = ["Start", "Target"],
        ["InRange_FloatFloat"] = ["Value", "Min", "Max", "Inclusive Min", "Inclusive Max"],

        /* Actor and components */
        ["K2_SetActorLocation"] = ["New Location", "Sweep", "Sweep Hit Result", "Teleport"],
        ["K2_SetActorRotation"] = ["New Rotation", "Teleport Physics"],
        ["K2_SetActorLocationAndRotation"] = ["New Location", "New Rotation", "Sweep", "Sweep Hit Result", "Teleport"],
        ["K2_SetActorTransform"] = ["New Transform", "Sweep", "Sweep Hit Result", "Teleport"],
        ["K2_AttachToActor"] = ["Parent Actor", "Socket Name", "Location Rule", "Rotation Rule", "Scale Rule", "Weld Simulated Bodies"],
        ["K2_AttachToComponent"] = ["Parent", "Socket Name", "Location Rule", "Rotation Rule", "Scale Rule", "Weld Simulated Bodies"],
        ["K2_DetachFromActor"] = ["Location Rule", "Rotation Rule", "Scale Rule"],
        ["SetActorHiddenInGame"] = ["New Hidden"],
        ["SetActorEnableCollision"] = ["New Actor Enable Collision"],
        ["SetActorTickEnabled"] = ["Enabled"],
        ["SetLifeSpan"] = ["In Lifespan"],
        ["SetVisibility"] = ["New Visibility", "Propagate to Children"],
        ["SetHiddenInGame"] = ["New Hidden", "Propagate to Children"],
        ["K2_SetWorldLocation"] = ["New Location", "Sweep", "Sweep Hit Result", "Teleport"],
        ["K2_SetRelativeLocation"] = ["New Location", "Sweep", "Sweep Hit Result", "Teleport"],
        ["K2_SetWorldRotation"] = ["New Rotation", "Sweep", "Sweep Hit Result", "Teleport"],
        ["K2_SetRelativeRotation"] = ["New Rotation", "Sweep", "Sweep Hit Result", "Teleport"],
        ["SetWorldScale3D"] = ["New Scale"],
        ["SetRelativeScale3D"] = ["New Scale 3D"],
        ["SetActive"] = ["New Active", "Reset"],
        ["Activate"] = ["Reset"],
        ["SetFloatParameter"] = ["Parameter Name", "Param"],
        ["SetVectorParameter"] = ["Parameter Name", "Param"],
        ["SetColorParameter"] = ["Parameter Name", "Param"],
        ["SetNiagaraVariableFloat"] = ["In Variable Name", "In Value"],
        ["SetNiagaraVariableVec3"] = ["In Variable Name", "In Value"],
        ["SetNiagaraVariableBool"] = ["In Variable Name", "In Value"],
        ["SetNiagaraVariableLinearColor"] = ["In Variable Name", "In Value"],
        ["SetScalarParameterValue"] = ["Parameter Name", "Parameter Value"],
        ["SetVectorParameterValue"] = ["Parameter Name", "Parameter Value"],
        ["SetTextureParameterValue"] = ["Parameter Name", "Parameter Value"],
        ["CreateDynamicMaterialInstance"] = ["Element Index", "Source Material", "Optional Name"],
        ["SetMaterial"] = ["Element Index", "Material"],
        ["PlayAnimMontage"] = ["Anim Montage", "In Play Rate", "Start Section Name"],
        ["Montage_Play"] = ["Montage to Play", "In Play Rate", "Return Value Type", "In Time to Start Montage At", "Stop All Montages"],
        ["Montage_Stop"] = ["In Blend Out Time", "Montage"],
        ["GetComponentByClass"] = ["Component Class"],
        ["GetOwner"] = [],
        ["K2_GetActorLocation"] = [],
        ["K2_GetActorRotation"] = [],
        ["GetActorForwardVector"] = [],
        ["K2_DestroyActor"] = [],
        ["K2_DestroyComponent"] = ["Object"],

        /* Gameplay abilities */
        ["K2_EndAbility"] = [],
        ["K2_CommitAbility"] = [],
        ["K2_ActivateAbility"] = [],
        ["GetAvatarActorFromActorInfo"] = [],
        ["GetOwningActorFromActorInfo"] = [],
        ["K2_ApplyGameplayEffectSpecToOwner"] = ["Effect Spec Handle"],
        ["BP_ApplyGameplayEffectToOwner"] = ["Gameplay Effect Class", "Gameplay Effect Level", "Stacks"],
        ["BP_ApplyGameplayEffectToTarget"] = ["Target", "Gameplay Effect Class", "Gameplay Effect Level", "Stacks"],
        ["MakeOutgoingGameplayEffectSpec"] = ["Gameplay Effect Class", "Level"],
        ["K2_AddGameplayCue"] = ["Gameplay Cue Tag", "Context", "Remove on Ability End"],
        ["K2_ExecuteGameplayCue"] = ["Gameplay Cue Tag", "Context"],
        ["K2_RemoveGameplayCue"] = ["Gameplay Cue Tag"],
        ["HasMatchingGameplayTag"] = ["Tag Container", "Tag"],
        ["MakeGameplayTagContainerFromTag"] = ["Single Tag"],
        ["BreakGameplayCueParameters"] = ["Parameters"],
        ["SendGameplayEventToActor"] = ["Actor", "Event Tag", "Payload"],
    };

    public static string[]? For(string function) => Parameters.GetValueOrDefault(function);

    /* KismetMathLibrary's operators, drawn as the compact node the editor puts down for them */
    public static string? Operator(string function)
    {
        var at = function.IndexOf('_');
        var stem = at > 0 ? function[..at] : function;

        return stem switch
        {
            "Add" => "+",
            "Subtract" => "-",
            "Multiply" => "×",
            "Divide" => "÷",
            "Percent" => "%",
            "Less" => "<",
            "Greater" => ">",
            "LessEqual" => "≤",
            "GreaterEqual" => "≥",
            "EqualEqual" => "==",
            "NotEqual" => "!=",
            "Not" when function == "Not_PreBool" => "NOT",
            "BooleanAND" => "AND",
            "BooleanOR" => "OR",
            "BooleanXOR" => "XOR",
            "BooleanNAND" => "NAND",
            "BooleanNOR" => "NOR",
            _ => null
        };
    }

    /* Conversions the compiler puts in for a pin of one type wired to another, drawn as a small node */
    public static bool IsConversion(string function) =>
        function.StartsWith("Conv_", StringComparison.Ordinal) || function.StartsWith("ConvertTo", StringComparison.Ordinal);
}
