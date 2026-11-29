using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace UnityLocalMcp
{
    static class EditCommands
    {
        const string Shapes =
            "empty, cube, sphere, capsule, cylinder, plane, quad, camera, directional_light, point_light, spot_light";

        const string Physics3D = "UnityEngine.PhysicsModule";
        const string Physics2D = "UnityEngine.Physics2DModule";

        // Names rather than types, so projects without these modules still compile.
        static readonly HashSet<string> SingleInstance = new HashSet<string>
        {
            "Animation", "Animator", "AudioListener", "Camera", "Canvas", "CanvasRenderer", "CharacterController",
            "Light", "MeshFilter", "NavMeshAgent", "ParticleSystem", "Rigidbody", "Rigidbody2D",
        };

        public static JToken CreateObject(Args args)
        {
            var name = args.Required("name");
            var parentPath = args.Text("parent");
            var parent = IsSceneRoot(parentPath) ? null : SceneObjects.Resolve(parentPath, "parent").transform;
            var prefabPath = args.Text("prefab");

            var gameObject = prefabPath.Length > 0
                ? InstantiatePrefab(prefabPath)
                : CreateShape(args.Text("shape").ToLowerInvariant());
            Undo.RegisterCreatedObjectUndo(gameObject, "Create object");
            gameObject.name = name;

            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null)
            {
                StageUtility.PlaceGameObjectInCurrentStage(gameObject);
                if (parent == null) parent = stage.prefabContentsRoot.transform;
            }

            var transform = gameObject.transform;
            if (parent != null)
            {
                // Keep the local values, so a new child sits at its parent's origin.
                var position = transform.localPosition;
                var rotation = transform.localRotation;
                var scale = transform.localScale;
                Undo.SetTransformParent(transform, parent, "Set parent");
                transform.localPosition = position;
                transform.localRotation = rotation;
                transform.localScale = scale;
            }

            ApplyTransform(transform, args);

            var result = new JObject
            {
                ["created"] = SceneObjects.PathOf(gameObject),
                ["position"] = Values.Format(transform.localPosition),
            };

            var color = args.Text("color");
            if (color.Length > 0) result["color"] = Materials.Apply(gameObject, Values.ToColor(color));

            return Finish(gameObject, result);
        }

        static GameObject CreateShape(string shape)
        {
            switch (shape)
            {
                case "":
                case "empty": return new GameObject();
                case "cube": return GameObject.CreatePrimitive(PrimitiveType.Cube);
                case "sphere": return GameObject.CreatePrimitive(PrimitiveType.Sphere);
                case "capsule": return GameObject.CreatePrimitive(PrimitiveType.Capsule);
                case "cylinder": return GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                case "plane": return GameObject.CreatePrimitive(PrimitiveType.Plane);
                case "quad": return GameObject.CreatePrimitive(PrimitiveType.Quad);
                case "camera": return new GameObject("Camera", typeof(Camera));
                case "directional_light": return CreateLight(LightType.Directional);
                case "point_light": return CreateLight(LightType.Point);
                case "spot_light": return CreateLight(LightType.Spot);
                default: throw new CommandException($"Unknown shape '{shape}'. Use one of: {Shapes}.");
            }
        }

        static GameObject CreateLight(LightType type)
        {
            var gameObject = new GameObject("Light", typeof(Light));
            gameObject.GetComponent<Light>().type = type;
            if (type == LightType.Directional) gameObject.transform.localEulerAngles = new Vector3(50f, -30f, 0f);
            return gameObject;
        }

        static GameObject InstantiatePrefab(string path)
        {
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (asset == null)
            {
                throw new CommandException($"No prefab at '{path}'. Use list_assets with type=Prefab to find it.");
            }

            var instance = PrefabUtility.InstantiatePrefab(asset) as GameObject;
            if (instance == null) throw new CommandException($"Could not create an instance of '{path}'.");
            return instance;
        }

        public static JToken UpdateObject(Args args)
        {
            var gameObject = SceneObjects.Resolve(args.Required("target"));
            var transform = gameObject.transform;
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            var changed = new List<string>();

            // Check every argument that can be wrong before changing anything.
            var newName = args.Text("new_name");
            var tag = args.Text("tag");
            if (tag.Length > 0) InspectCommands.RequireTag(tag);
            var active = args.OptionalBool("active");

            var parentPath = args.Text("parent");
            Transform newParent = null;
            if (parentPath.Length > 0)
            {
                if (!IsSceneRoot(parentPath)) newParent = SceneObjects.Resolve(parentPath, "parent").transform;
                else if (stage != null) newParent = stage.prefabContentsRoot.transform;

                if (newParent != null && newParent.IsChildOf(transform))
                {
                    throw new CommandException("An object cannot be moved under itself or its own child.");
                }
            }

            Undo.RecordObject(gameObject, "Update object");
            if (newName.Length > 0)
            {
                gameObject.name = newName;
                changed.Add("name");
            }

            if (tag.Length > 0)
            {
                gameObject.tag = tag;
                changed.Add("tag");
            }

            if (active.HasValue)
            {
                gameObject.SetActive(active.Value);
                changed.Add("active");
            }

            PrefabUtility.RecordPrefabInstancePropertyModifications(gameObject);

            if (parentPath.Length > 0)
            {
                Undo.SetTransformParent(transform, newParent, "Set parent");
                changed.Add("parent");
            }

            changed.AddRange(ApplyTransform(transform, args));

            if (changed.Count == 0)
            {
                throw new CommandException(
                    "Nothing to change. Set new_name, parent, position, rotation, scale, active or tag.");
            }

            return Finish(gameObject, new JObject
            {
                ["updated"] = SceneObjects.PathOf(gameObject),
                ["changed"] = new JArray(changed.Select(c => (object)c).ToArray()),
            });
        }

        static List<string> ApplyTransform(Transform transform, Args args)
        {
            var position = args.Text("position");
            var rotation = args.Text("rotation");
            var scale = args.Text("scale");
            var changed = new List<string>();
            if (position.Length + rotation.Length + scale.Length == 0) return changed;

            Undo.RecordObject(transform, "Set transform");
            if (position.Length > 0)
            {
                transform.localPosition = Values.ToVector3(position);
                changed.Add("position");
            }

            if (rotation.Length > 0)
            {
                transform.localEulerAngles = Values.ToVector3(rotation);
                changed.Add("rotation");
            }

            if (scale.Length > 0)
            {
                // A single number means the same scale on every axis.
                var n = Values.Numbers(scale, 1, 3);
                transform.localScale = n.Length == 1 ? Vector3.one * n[0] : new Vector3(n[0], n[1], n[2]);
                changed.Add("scale");
            }

            PrefabUtility.RecordPrefabInstancePropertyModifications(transform);
            return changed;
        }

        public static JToken DeleteObject(Args args)
        {
            var gameObject = SceneObjects.Resolve(args.Required("target"));
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && gameObject == stage.prefabContentsRoot)
            {
                throw new CommandException("The root of the open prefab cannot be deleted.");
            }

            if (PrefabUtility.IsPartOfPrefabInstance(gameObject) &&
                !PrefabUtility.IsOutermostPrefabInstanceRoot(gameObject) &&
                !PrefabUtility.IsAddedGameObjectOverride(gameObject))
            {
                throw new CommandException(
                    "This object belongs to a prefab instance. Disable it with update_object active=false, " +
                    "or delete the whole instance.");
            }

            var path = SceneObjects.PathOf(gameObject);
            var descendants = gameObject.GetComponentsInChildren<Transform>(true).Length - 1;
            var scene = gameObject.scene;
            Undo.DestroyObjectImmediate(gameObject);
            if (!EditorApplication.isPlaying) EditorSceneManager.MarkSceneDirty(scene);

            var result = new JObject { ["deleted"] = path };
            if (descendants > 0) result["childrenDeleted"] = descendants;
            return AddPlayNote(result);
        }

        public static JToken AddComponent(Args args)
        {
            var gameObject = SceneObjects.Resolve(args.Required("target"));
            var type = ComponentTypes.Resolve(args.Required("component"));
            if (type.IsAbstract || typeof(Transform).IsAssignableFrom(type))
            {
                throw new CommandException($"{type.Name} cannot be added. Choose a concrete component.");
            }

            // Checked first because Unity answers these with a dialog that blocks the editor.
            var blocker = Blocker(gameObject, type);
            if (blocker != null)
            {
                throw new CommandException(blocker.GetType() == type
                    ? $"The object already has a {type.Name}."
                    : $"{type.Name} conflicts with the {blocker.GetType().Name} on this object. " +
                      "Remove that first or use another object.");
            }

            var added = Undo.AddComponent(gameObject, type);
            if (added == null)
            {
                throw new CommandException($"Unity refused to add {type.Name}. It may conflict with another component.");
            }

            return Finish(gameObject, new JObject
            {
                ["added"] = added.GetType().Name,
                ["to"] = SceneObjects.PathOf(gameObject),
            });
        }

        /// <summary>
        /// The component that stops this type from being added, or null. Unity offers no public
        /// way to ask, so this covers its single-instance, renderer and 2D/3D physics rules.
        /// </summary>
        static Component Blocker(GameObject gameObject, Type type)
        {
            for (var t = type; t != null && t != typeof(Component); t = t.BaseType)
            {
                if (!t.IsDefined(typeof(DisallowMultipleComponent), false)) continue;
                var existing = gameObject.GetComponent(t);
                if (existing != null) return existing;
            }

            if (SingleInstance.Contains(type.Name) && IsEngineType(type))
            {
                var existing = gameObject.GetComponent(type);
                if (existing != null) return existing;
            }

            if (typeof(Renderer).IsAssignableFrom(type) || type.Name == "ParticleSystem")
            {
                var renderer = gameObject.GetComponent<Renderer>();
                if (renderer != null) return renderer;
            }

            if (type == typeof(MeshFilter))
            {
                var sprite = gameObject.GetComponent<SpriteRenderer>();
                if (sprite != null) return sprite;
            }

            var opposite = type.Assembly.GetName().Name == Physics3D ? Physics2D
                : type.Assembly.GetName().Name == Physics2D ? Physics3D
                : null;
            if (opposite == null) return null;

            return gameObject.GetComponents<Component>()
                .FirstOrDefault(c => c != null && c.GetType().Assembly.GetName().Name == opposite);
        }

        static bool IsEngineType(Type type) => type.Assembly.GetName().Name.StartsWith("UnityEngine");

        public static JToken RemoveComponent(Args args)
        {
            var gameObject = SceneObjects.Resolve(args.Required("target"));
            var component = ComponentTypes.Find(gameObject, args.Required("component"));
            if (component is Transform) throw new CommandException("A Transform cannot be removed.");

            var type = component.GetType();
            foreach (var other in gameObject.GetComponents<Component>().Where(c => c != null && c != component))
            {
                foreach (RequireComponent rule in other.GetType().GetCustomAttributes(typeof(RequireComponent), true))
                {
                    foreach (var required in new[] { rule.m_Type0, rule.m_Type1, rule.m_Type2 })
                    {
                        if (required != null && required.IsInstanceOfType(component) &&
                            gameObject.GetComponents(required).Length <= 1)
                        {
                            throw new CommandException(
                                $"{other.GetType().Name} needs {type.Name}. Remove {other.GetType().Name} first.");
                        }
                    }
                }
            }

            Undo.DestroyObjectImmediate(component);
            return Finish(gameObject, new JObject
            {
                ["removed"] = type.Name,
                ["from"] = SceneObjects.PathOf(gameObject),
            });
        }

        public static JToken SetProperty(Args args)
        {
            var gameObject = SceneObjects.Resolve(args.Required("target"));
            var component = ComponentTypes.Find(gameObject, args.Required("component"));
            var name = args.Required("property");

            using (var serialized = new SerializedObject(component))
            {
                var property = SerializedValues.Find(serialized, name);
                var path = property.propertyPath;
                SerializedValues.Assign(property, args.Raw("value"));
                serialized.ApplyModifiedProperties();
                serialized.Update();

                return Finish(gameObject, new JObject
                {
                    ["target"] = SceneObjects.PathOf(gameObject),
                    ["component"] = component.GetType().Name,
                    ["property"] = path,
                    ["value"] = SerializedValues.Describe(serialized.FindProperty(path)),
                });
            }
        }

        public static JToken SetColor(Args args)
        {
            var gameObject = SceneObjects.Resolve(args.Required("target"));
            var applied = Materials.Apply(gameObject, Values.ToColor(args.Required("color")));
            return Finish(gameObject, new JObject
            {
                ["colored"] = SceneObjects.PathOf(gameObject),
                ["applied"] = applied,
            });
        }

        public static JToken CreatePrefab(Args args)
        {
            var gameObject = SceneObjects.Resolve(args.Required("target"));
            var path = ProjectPaths.Normalise(args.Required("path"));
            if (!path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                throw new CommandException("A prefab path must end in .prefab, such as Assets/Prefabs/Enemy.prefab.");
            }

            var full = ProjectPaths.InAssets(path);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && path.Equals(stage.assetPath, StringComparison.OrdinalIgnoreCase))
            {
                throw new CommandException("That prefab is the one open in Prefab Mode. Choose another path.");
            }

            if (PrefabUtility.IsPartOfPrefabInstance(gameObject) &&
                !PrefabUtility.IsOutermostPrefabInstanceRoot(gameObject) &&
                !PrefabUtility.IsAddedGameObjectOverride(gameObject))
            {
                throw new CommandException(
                    "This object is inside a prefab instance. Use the instance's top object instead.");
            }

            var result = new JObject { ["prefab"] = path };
            if (File.Exists(full))
            {
                if (args.OptionalBool("overwrite") != true)
                {
                    throw new CommandException($"'{path}' already exists. Call again with overwrite=true to replace it.");
                }

                result["previousVersion"] = ScriptCommands.Backup(full);
            }

            Materials.EnsureFolder(path.Substring(0, path.LastIndexOf('/')));

            // The automated mode never opens a dialog, which would block the editor.
            PrefabUtility.SaveAsPrefabAssetAndConnect(
                gameObject, path, InteractionMode.AutomatedAction, out var saved);
            if (!saved)
            {
                throw new CommandException(
                    "Unity could not save the prefab. Check get_console_logs; a missing script is a common cause.");
            }

            result["linked"] = SceneObjects.PathOf(gameObject);
            return Finish(gameObject, result);
        }

        static bool IsSceneRoot(string parent) =>
            parent.Length == 0 || parent == "/" || parent.Equals("none", StringComparison.OrdinalIgnoreCase);

        static JToken Finish(GameObject gameObject, JObject result)
        {
            if (!EditorApplication.isPlaying) EditorSceneManager.MarkSceneDirty(gameObject.scene);
            return AddPlayNote(result);
        }

        static JObject AddPlayNote(JObject result)
        {
            if (EditorApplication.isPlaying)
            {
                result["note"] = "Unity is in Play mode, so this change is lost when it stops.";
            }

            return result;
        }
    }
}
