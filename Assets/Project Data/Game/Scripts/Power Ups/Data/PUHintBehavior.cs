using Watermelon.BusStop;
using System.Collections.Generic;
using UnityEngine;

namespace Watermelon
{
    public class PUHintBehavior : PUBehavior
    {
        private PUHintSettings customSettings;

        private TweenCase[] scaleTweenCases;
        private TweenCase disableTweenCase;

        // the customer this hint is serving (it may leave before the dishes arrive)
        private BusBehavior busBehavior;

        private static int DockCount(LevelElement.Type type)
        {
            int count = 0;
            foreach (SlotBehavior slot in DockBehavior.Slots)
                if (slot.IsOccupied && slot.SlotCase.Behavior != null && slot.SlotCase.Behavior.LevelElement.ElementType == type)
                    count++;
            return count;
        }

        public override void Initialise()
        {
            customSettings = (PUHintSettings)settings;
        }

        public override bool Activate()
        {
            int requiredElementsCount = 3;
            LevelElement.Type characterType = LevelElement.Type.Empty;

            if(!GameController.Data.ActivateVehicles)
            {
                List<BaseCharacterBehavior> dockCharacters = DockBehavior.GetHintCharacters();
                if (dockCharacters.IsNullOrEmpty())
                {
                    List<LevelElementBehavior> activeCharacters = LevelController.GetActiveBlocks(true);
                    if (!activeCharacters.IsNullOrEmpty())
                    {
                        characterType = activeCharacters[Random.Range(0, activeCharacters.Count - 1)].LevelElement.ElementType;
                    }
                }
                else
                {
                    characterType = dockCharacters[0].LevelElement.ElementType;

                    requiredElementsCount -= dockCharacters.Count;
                }
            }
            else
            {
                busBehavior = EnvironmentBehavior.CollectingBus;
                if (busBehavior == null)
                    return false;
                characterType = busBehavior.Type;

                // Dishes of this kind already on the tray, or flying to it, are served to this
                // customer by the tray itself, so the hint only brings the rest. Counting only the
                // seated ones let the hint seat a 4th dish on a 3-seat customer and throw.
                requiredElementsCount -= busBehavior.PassengersCount + DockCount(characterType) + LevelController.FlyingToDockCount(characterType);
                if (requiredElementsCount <= 0)
                    return false;   // nothing left to bring: the power-up is not spent
            }

            if(characterType != LevelElement.Type.Empty)
            {
                if (!GameController.Data.ActivateVehicles)
                {
                    if(DockBehavior.GetSlotsAvailable() < requiredElementsCount)
                    {
                        return false;
                    }
                }
                else
                {
                    if(!EnvironmentBehavior.CollectingBus.IsAvailableToEnter)
                    {
                        return false;
                    }
                }

                IsBusy = true;

                List<BaseCharacterBehavior> targetCharacters = new List<BaseCharacterBehavior>();

                List<LevelElementBehavior> levelElements = LevelController.GetLevelElementsByType(characterType);
                for (int i = 0; i < levelElements.Count; i++)
                {
                    targetCharacters.Add((BaseCharacterBehavior)levelElements[i]);

                    requiredElementsCount--;

                    if (requiredElementsCount <= 0)
                        break;
                }

                if (requiredElementsCount > 0)
                {
                    List<LevelElementBehavior> spawnerElements = LevelController.GetLevelElementsByType(LevelElement.Type.Spawner);
                    for (int i = 0; i < spawnerElements.Count; i++)
                    {
                        SpawnerElementBehavior spawner = (SpawnerElementBehavior)spawnerElements[i];
                        while (spawner.TryToRemoveElement(characterType))
                        {
                            BaseCharacterBehavior spawnedCharacter = (BaseCharacterBehavior)LevelController.SpawnLevelObject(characterType, Vector3.zero);
                            spawnedCharacter.transform.localScale = Vector3.zero;

                            targetCharacters.Add(spawnedCharacter);

                            requiredElementsCount--;

                            if (requiredElementsCount <= 0)
                                break;
                        }

                        if (requiredElementsCount <= 0)
                            break;
                    }
                }

                scaleTweenCases = new TweenCase[targetCharacters.Count];
                for (int i = 0; i < scaleTweenCases.Length; i++)
                {
                    BaseCharacterBehavior targetCharacter = targetCharacters[i];

                    targetCharacter.DisableEffect();
                    scaleTweenCases[i] = targetCharacter.transform.DOScale(0.0f, 0.3f).SetEasing(Ease.Type.CircOut).OnComplete(() =>
                    {
                        LevelController.RemoveUnplayableElement(targetCharacter);

                        if (!GameController.Data.ActivateVehicles)
                        {
                            LevelController.OnElementSubmittedToSlot(targetCharacter, true);
                        }
                        else
                        {
                            // Seat it on the customer the hint was for. If that customer left or
                            // filled up during the 0.3 s shrink, the dish goes to the tray instead
                            // (served from there to the next customer who wants it). Only a full
                            // tray can still drop it, as it would any dish.
                            BusBehavior bus = EnvironmentBehavior.CollectingBus;
                            bool seated = bus != null && bus == busBehavior && bus.Type == targetCharacter.LevelElement.ElementType
                                          && bus.CollectInstant(targetCharacter);
                            if (!seated)
                            {
                                targetCharacter.transform.localScale = Vector3.one;
                                LevelController.OnElementSubmittedToSlot(targetCharacter, true);
                            }
                        }
                    });
                }

                disableTweenCase = Tween.DelayedCall(1.0f, () =>
                {
                    IsBusy = false;
                });

                return true;
            }

            return false;
        }

        public override void ResetBehavior()
        {
            if(!scaleTweenCases.IsNullOrEmpty())
            {
                for (int i = 0; i < scaleTweenCases.Length; i++)
                {
                    scaleTweenCases[i].KillActive();
                }
            }

            disableTweenCase.KillActive();

            IsBusy = false;
        }
    }
}
