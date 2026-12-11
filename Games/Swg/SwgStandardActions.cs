namespace VisualControlsBinder.Games;

internal static class SwgStandardActions
{
    // These command identifiers are shared by the standard ground and space input maps.
    internal static IReadOnlyList<string> Ground { get; } = """
        CMD_autoRun CMD_cameraLock CMD_cameraPathAddWaypoint CMD_cameraPathDeleteLastWaypoint CMD_cameraPathNormal
        CMD_cameraPathPlayback CMD_cameraPitchBackward CMD_cameraPitchForward CMD_cameraReset CMD_cameraYawLeft
        CMD_cameraYawRight CMD_cameraZoomIn CMD_cameraZoomOut CMD_chaseCamera CMD_chatBackspace
        CMD_chatCommandCompletion CMD_chatCopy CMD_chatCursorEnd CMD_chatCursorHome CMD_chatCursorLeft
        CMD_chatCursorLeftOneWord CMD_chatCursorRight CMD_chatCursorRightOneWord CMD_chatCut CMD_chatDelete
        CMD_chatEnter CMD_chatFontBigger CMD_chatFontSmaller CMD_chatHistoryDown CMD_chatHistoryUp CMD_chatPaste
        CMD_debugKeyContext1 CMD_debugKeyContext2 CMD_debugPortalCamera CMD_decorationCameraAscend
        CMD_decorationCameraBackward CMD_decorationCameraDescend CMD_decorationCameraForward
        CMD_decorationCameraPitchDown CMD_decorationCameraPitchUp CMD_decorationCameraStrafeLeft
        CMD_decorationCameraStrafeRight CMD_decorationCameraYawLeft CMD_decorationCameraYawRight
        CMD_decorationCameraZoomIn CMD_decorationCameraZoomOut CMD_decorationExit CMD_decorationNudgeBack
        CMD_decorationNudgeDown CMD_decorationNudgeForward CMD_decorationNudgeLeft CMD_decorationNudgeRight
        CMD_decorationNudgeUp CMD_decorationOrbit CMD_decorationRedo CMD_decorationResetRotation
        CMD_decorationSnapModifier CMD_decorationSnapRotationCCW CMD_decorationSnapRotationCW
        CMD_decorationSnapToSurface CMD_decorationToggleGizmoMode CMD_decorationUiToggleHud CMD_decorationUndo
        CMD_down CMD_environmentPause CMD_fillMode CMD_freeCamera CMD_freeChaseCamera CMD_jump CMD_left
        CMD_mouseWalk CMD_panorama CMD_pause CMD_petToolbarSlot0 CMD_petToolbarSlot1 CMD_petToolbarSlot2
        CMD_petToolbarSlot3 CMD_petToolbarSlot4 CMD_petToolbarSlot5 CMD_petToolbarSlot6 CMD_petToolbarSlot7
        CMD_petToolbarSlot8 CMD_postureKneel CMD_postureProne CMD_postureSit CMD_postureStand CMD_primaryAction
        CMD_primaryActionAndAttack CMD_primaryAttack CMD_pushToTalk CMD_radarMap CMD_radialMenu CMD_right
        CMD_screenShot360 CMD_secondaryAttack CMD_setIntendedTarget CMD_spinCamera CMD_targetAndRadialMenu
        CMD_targetGroup0 CMD_targetGroup1 CMD_targetGroup2 CMD_targetGroup3 CMD_targetGroup4 CMD_targetGroup5
        CMD_targetGroup6 CMD_targetSelf CMD_terrainShowLod CMD_toggleAutoAim CMD_toggleButtonBar
        CMD_toggleEnvironment CMD_toggleLight CMD_toggleRepeatPrimaryAttack CMD_toggleRunMomentary CMD_turnLeft
        CMD_turnRight CMD_uiAppearance CMD_uiCharacterSheet CMD_uiChatBubblesClear CMD_uiChatCollapse
        CMD_uiChatRoomBrowser CMD_uiChatTabNext CMD_uiChatTabPrev CMD_uiCommandBrowser CMD_uiCommunity
        CMD_uiCycleTargetInward CMD_uiCycleTargetOutward CMD_uiCycleTargetsOutwardAll CMD_uiDataPad CMD_uiDebugPrint
        CMD_uiExpertise CMD_uiGCWInfo CMD_uiGameMenuActivate CMD_uiInventoryClose CMD_uiMyCollections CMD_uiOptions
        CMD_uiPersistentMessageBrowser CMD_uiPlanetMap CMD_uiPointerToggle CMD_uiQuestBuilder CMD_uiQuestJournal
        CMD_uiRadarRangeDecrease CMD_uiRadarRangeIncrease CMD_uiRoadmap CMD_uiService CMD_uiStartChat
        CMD_uiStartChatCommand CMD_uiStartChatGroup CMD_uiStartChatReply CMD_uiStartChatTell CMD_uiTcg
        CMD_uiToggleHud CMD_uiToolbarPane00 CMD_uiToolbarPane01 CMD_uiToolbarPane02 CMD_uiToolbarPane03
        CMD_uiToolbarPane04 CMD_uiToolbarPane05 CMD_uiToolbarPane06 CMD_uiToolbarPane07 CMD_uiToolbarPane08
        CMD_uiToolbarPane09 CMD_uiToolbarPane10 CMD_uiToolbarPane11 CMD_uiToolbarPaneNext CMD_uiToolbarPanePrev
        CMD_uiToolbarSlot00 CMD_uiToolbarSlot01 CMD_uiToolbarSlot02 CMD_uiToolbarSlot03 CMD_uiToolbarSlot04
        CMD_uiToolbarSlot05 CMD_uiToolbarSlot06 CMD_uiToolbarSlot07 CMD_uiToolbarSlot08 CMD_uiToolbarSlot09
        CMD_uiToolbarSlot10 CMD_uiToolbarSlot11 CMD_uiToolbarSlot12 CMD_uiToolbarSlot13 CMD_uiToolbarSlot14
        CMD_uiToolbarSlot15 CMD_uiToolbarSlot16 CMD_uiToolbarSlot17 CMD_uiToolbarSlot18 CMD_uiToolbarSlot19
        CMD_uiToolbarSlot20 CMD_uiToolbarSlot21 CMD_uiToolbarSlot22 CMD_uiToolbarSlot23 CMD_uiToolbarSlot24
        CMD_uiToolbarSlot25 CMD_uiToolbarSlot26 CMD_uiToolbarSlot27 CMD_uiToolbarSlot28 CMD_uiToolbarSlot29
        CMD_uiToolbarSlot30 CMD_uiToolbarSlot31 CMD_uiToolbarSlot32 CMD_uiToolbarSlot33 CMD_uiToolbarSlot34
        CMD_uiToolbarSlot35 CMD_uiToolbarSlot36 CMD_uiToolbarSlot37 CMD_uiToolbarSlot38 CMD_uiToolbarSlot39
        CMD_uiToolbarSlot40 CMD_uiToolbarSlot41 CMD_uiToolbarSlot42 CMD_uiToolbarSlot43 CMD_uiToolbarSlot44
        CMD_uiToolbarSlot45 CMD_uiToolbarSlot46 CMD_uiToolbarSlot47 CMD_uiToolbarSlot48 CMD_uiToolbarSlot49
        CMD_uiToolbarSlot50 CMD_uiToolbarSlot51 CMD_uiToolbarSlot52 CMD_uiToolbarSlot53 CMD_uiToolbarSlot54
        CMD_uiToolbarSlot55 CMD_uiToolbarSlot56 CMD_uiToolbarSlot57 CMD_uiToolbarSlot58 CMD_uiToolbarSlot59
        CMD_uiToolbarSlot60 CMD_uiToolbarSlot61 CMD_uiToolbarSlot62 CMD_uiToolbarSlot63 CMD_uiToolbarSlot64
        CMD_uiToolbarSlot65 CMD_uiToolbarSlot66 CMD_uiToolbarSlot67 CMD_uiToolbarSlot68 CMD_uiToolbarSlot69
        CMD_uiToolbarSlot70 CMD_uiToolbarSlot71 CMD_untarget CMD_untargetOnly CMD_vtuneCounter CMD_vtunePause
        CMD_vtuneResume CMD_walk CMD_warpPlayerToFreeCamera
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    internal static IReadOnlyList<string> Space { get; } = """
        CMD_autopilotLevelShip CMD_cameraLock CMD_cameraPathAddWaypoint CMD_cameraPathDeleteLastWaypoint
        CMD_cameraPathNormal CMD_cameraPathPlayback CMD_cameraPitchBackward CMD_cameraPitchForward CMD_cameraReset
        CMD_cameraYawLeft CMD_cameraYawRight CMD_cameraZoomIn CMD_cameraZoomOut CMD_chaseCamera CMD_chatBackspace
        CMD_chatCommandCompletion CMD_chatCopy CMD_chatCursorEnd CMD_chatCursorHome CMD_chatCursorLeft
        CMD_chatCursorLeftOneWord CMD_chatCursorRight CMD_chatCursorRightOneWord CMD_chatCut CMD_chatDelete
        CMD_chatEnter CMD_chatFontBigger CMD_chatFontSmaller CMD_chatHistoryDown CMD_chatHistoryUp CMD_chatPaste
        CMD_clearCombatQueue CMD_console CMD_debugKeyContext1 CMD_debugKeyContext2 CMD_debugPortalCamera
        CMD_defaultAction CMD_dock CMD_environmentPause CMD_escapePod CMD_examine CMD_fillMode CMD_freeCamera
        CMD_freeChaseCamera CMD_joystickPov CMD_leaveStation CMD_panorama CMD_pause CMD_pitch CMD_pushToTalk
        CMD_radarMap CMD_radialMenu CMD_rearView CMD_requestSpaceTrainer CMD_roll CMD_screenShot360
        CMD_shipCycleNextMissileGroup CMD_shipCycleNextProjectileGroup CMD_shipCyclePreviousMissileGroup
        CMD_shipCyclePreviousProjectileGroup CMD_shipFireAndCycleCurrentMissileGroup
        CMD_shipFireAndCycleCurrentProjectileGroup CMD_shipFireCountermeasures CMD_shipFireCurrentMissileGroup
        CMD_shipFireCurrentProjectileGroup CMD_shipFireTractor CMD_shipFireWeapon0 CMD_shipFireWeapon1
        CMD_shipFireWeapon2 CMD_shipFireWeapon3 CMD_shipFireWeapon4 CMD_shipFireWeapon5 CMD_shipFireWeapon6
        CMD_shipFireWeapon7 CMD_shipFireWeaponAll CMD_shipFireWeaponGroup0 CMD_shipFireWeaponGroup1
        CMD_shipFireWeaponGroup2 CMD_shipFireWeaponGroup3 CMD_shipFireWeaponGroup4 CMD_shipFireWeaponGroup5
        CMD_shipFireWeaponGroup6 CMD_shipFireWeaponGroup7 CMD_shipHyperSpaceMap CMD_shipInspectTarget
        CMD_shipMatchSpeed CMD_shipOpenCloseWings CMD_shipPitchDown CMD_shipPitchUp CMD_shipRollLeft
        CMD_shipRollRight CMD_shipStopFiringTractor CMD_shipThrottleDeltaAxis CMD_shipThrottleDeltaSlider
        CMD_shipThrottleDown CMD_shipThrottleFull CMD_shipThrottleSetAxis CMD_shipThrottleSetSlider
        CMD_shipThrottleStop CMD_shipThrottleUp CMD_shipToggleTractor CMD_shipYawLeft CMD_shipYawRight
        CMD_spaceTargetClosestCapShip CMD_spaceTargetClosestEnemy CMD_spaceTargetClosestEnemyPlayer
        CMD_spaceTargetClosestFriend CMD_spaceTargetClosestFriendPlayer CMD_spaceTargetClosestMissionCritical
        CMD_spaceTargetClosestNPCShip CMD_spaceTargetClosestPlayerShip CMD_spaceTargetClosestShip
        CMD_spaceTargetGroupLeader CMD_spaceTargetLastEnemyThatShotPlayer CMD_spaceTargetNext
        CMD_spaceTargetNextEnemy CMD_spaceTargetNextEnemyPlayer CMD_spaceTargetNextFriendly
        CMD_spaceTargetNextFriendlyPlayer CMD_spaceTargetNextGroupMember
        CMD_spaceTargetNextOnScreenUnderVariableReticle CMD_spaceTargetPrevious CMD_spaceTargetPreviousEnemy
        CMD_spaceTargetPreviousEnemyPlayer CMD_spaceTargetPreviousFriendly CMD_spaceTargetPreviousFriendlyPlayer
        CMD_spaceTargetPreviousGroupMember CMD_spaceTargetPreviousOnScreenUnderVariableReticle
        CMD_spaceTargetStationAndComm CMD_spaceTargetUnderReticle CMD_spinCamera CMD_swapRollYawAxes
        CMD_targetAtCursor CMD_targetGroup0 CMD_targetGroup1 CMD_targetGroup2 CMD_targetGroup3 CMD_targetGroup4
        CMD_targetGroup5 CMD_targetGroup6 CMD_targetGroup7 CMD_targetLock CMD_targetSelf CMD_terrainShowLod
        CMD_toggleEnvironment CMD_toggleGimbal CMD_uiAppearance CMD_uiBoosterToggle CMD_uiCharacterSheet
        CMD_uiChatBubblesClear CMD_uiChatCollapse CMD_uiChatRoomBrowser CMD_uiChatTabNext CMD_uiChatTabPrev
        CMD_uiComm CMD_uiCommandBrowser CMD_uiCommunity CMD_uiConversationResponse0 CMD_uiConversationResponse1
        CMD_uiConversationResponse2 CMD_uiConversationResponse3 CMD_uiConversationResponse4
        CMD_uiConversationResponse5 CMD_uiConversationStart CMD_uiConversationStop
        CMD_uiCycleComponentTargetBackward CMD_uiCycleComponentTargetForward CMD_uiCycleTargetNext
        CMD_uiCycleTargetPrev CMD_uiDataPad CMD_uiDebugPrint CMD_uiExpertise CMD_uiFollowTarget CMD_uiGCWInfo
        CMD_uiGameMenuActivate CMD_uiHolocron CMD_uiInventoryClose CMD_uiMyCollections CMD_uiOptions
        CMD_uiPersistentMessageBrowser CMD_uiPlanetMap CMD_uiPointerToggle CMD_uiQuestBuilder CMD_uiQuestJournal
        CMD_uiRadarRangeDecrease CMD_uiRadarRangeIncrease CMD_uiRoadmap CMD_uiService CMD_uiShipComponentDetails
        CMD_uiSkills CMD_uiSpaceZoneMap CMD_uiStartChat CMD_uiStartChatCommand CMD_uiStartChatGroup
        CMD_uiStartChatReply CMD_uiStartChatTell CMD_uiTcg CMD_uiToggleChatBubblesMinimized CMD_uiToggleHud
        CMD_uiToggleObjectNames CMD_uiToolbarPane00 CMD_uiToolbarPane01 CMD_uiToolbarPane02 CMD_uiToolbarPane03
        CMD_uiToolbarPane04 CMD_uiToolbarPane05 CMD_uiToolbarPane06 CMD_uiToolbarPane07 CMD_uiToolbarPane08
        CMD_uiToolbarPane09 CMD_uiToolbarPane10 CMD_uiToolbarPane11 CMD_uiToolbarPaneNext CMD_uiToolbarPanePrev
        CMD_uiToolbarSlot00 CMD_uiToolbarSlot01 CMD_uiToolbarSlot02 CMD_uiToolbarSlot03 CMD_uiToolbarSlot04
        CMD_uiToolbarSlot05 CMD_uiToolbarSlot06 CMD_uiToolbarSlot07 CMD_uiToolbarSlot08 CMD_uiToolbarSlot09
        CMD_uiToolbarSlot10 CMD_uiToolbarSlot11 CMD_uiToolbarSlot12 CMD_uiToolbarSlot13 CMD_uiToolbarSlot14
        CMD_uiToolbarSlot15 CMD_uiToolbarSlot16 CMD_uiToolbarSlot17 CMD_uiToolbarSlot18 CMD_uiToolbarSlot19
        CMD_uiToolbarSlot20 CMD_uiToolbarSlot21 CMD_uiToolbarSlot22 CMD_uiToolbarSlot23 CMD_uiWeaponGroupAssignment
        CMD_untarget CMD_untargetOnly CMD_vtuneCounter CMD_vtunePause CMD_vtuneResume CMD_warpPlayerToFreeCamera
        CMD_yaw
        """.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
}
