using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace S2Bridge
{
    /// <summary>
    /// Custom MaterialEditor for every S2Source/* shader. Groups properties
    /// into collapsible foldout sections driven by [Header(...)] annotations
    /// in the .shader file, so the Inspector stops being a 60-slider wall.
    /// Foldout open/closed state persists per-shader via EditorPrefs.
    ///
    /// Wire into a shader by appending `CustomEditor "S2Bridge.S2BridgeShaderGUI"`
    /// after FallBack, before the final closing brace.
    /// </summary>
    public sealed class S2BridgeShaderGUI : ShaderGUI
    {
        private const string PrefPrefix = "S2Bridge.Foldout.";
        private const string DefaultSectionTitle = "Main";

        // Pixel gap between the foldout chevron and the section title. Bump
        // this to push the label further right of the arrow.
        private const float ChevronToLabelGap = 5f;
        private const float ChevronWidth      = 14f;

        private GUIStyle _foldoutStyle;
        private GUIStyle _headerLabelStyle;
        private GUIStyle _boxStyle;

        public override void OnGUI(MaterialEditor materialEditor, MaterialProperty[] properties)
        {
            var mat = materialEditor.target as Material;
            if (mat == null || mat.shader == null)
            {
                base.OnGUI(materialEditor, properties);
                return;
            }

            EnsureStyles();

            var sections = BuildSections(mat.shader, properties);
            string keyBase = PrefPrefix + mat.shader.name + ".";

            for (int s = 0; s < sections.Count; s++)
            {
                var section = sections[s];
                if (section.Properties.Count == 0) continue;

                string key = keyBase + section.Title;
                // First section open by default; everything else closed.
                bool defaultOpen = s == 0;
                bool open = EditorPrefs.GetBool(key, defaultOpen);

                EditorGUILayout.BeginVertical(_boxStyle);
                bool newOpen = DrawFoldoutHeader(open, section.Title);
                if (newOpen != open)
                    EditorPrefs.SetBool(key, newOpen);

                if (newOpen)
                {
                    EditorGUILayout.Space(2);
                    EditorGUI.indentLevel++;
                    foreach (var prop in section.Properties)
                    {
                        // ShaderProperty respects all decorators ([Toggle],
                        // [Enum], [Range], [HideInInspector], etc.) and
                        // draws texture tiling/offset where applicable.
                        materialEditor.ShaderProperty(prop, prop.displayName);
                    }
                    EditorGUI.indentLevel--;
                    EditorGUILayout.Space(2);
                }
                EditorGUILayout.EndVertical();
            }

            // Standard footer: queue, GPU instancing, double-sided GI.
            EditorGUILayout.Space(6);
            EditorGUILayout.LabelField("Render Settings", EditorStyles.boldLabel);
            materialEditor.RenderQueueField();
            materialEditor.EnableInstancingField();
            materialEditor.DoubleSidedGIField();
        }

        // Draw the foldout arrow and the section title as separate rects so
        // we control the gap between them. Unity's EditorGUILayout.Foldout
        // glues the chevron to the text with no padding API — splitting the
        // row lets us pick the spacing per pixel. Both the chevron rect and
        // the label rect are clickable to toggle the section.
        private bool DrawFoldoutHeader(bool open, string title)
        {
            Rect row = GUILayoutUtility.GetRect(GUIContent.none, _foldoutStyle,
                GUILayout.Height(EditorGUIUtility.singleLineHeight + 2f),
                GUILayout.ExpandWidth(true));

            Rect arrowRect = new Rect(row.x, row.y, ChevronWidth, row.height);
            Rect labelRect = new Rect(
                row.x + ChevronWidth + ChevronToLabelGap, row.y,
                row.width - ChevronWidth - ChevronToLabelGap, row.height);

            bool newOpen = EditorGUI.Foldout(arrowRect, open, GUIContent.none, true);
            // Use a plain bold label style here — passing _foldoutStyle would
            // also draw its chevron background, producing a second arrow.
            EditorGUI.LabelField(labelRect, title, _headerLabelStyle);

            // Make the label area also toggle the section on click.
            Event evt = Event.current;
            if (evt.type == EventType.MouseDown && evt.button == 0
                && labelRect.Contains(evt.mousePosition))
            {
                newOpen = !open;
                evt.Use();
                GUI.changed = true;
            }
            return newOpen;
        }

        private static List<Section> BuildSections(Shader shader, MaterialProperty[] properties)
        {
            var sections = new List<Section>();
            var current = new Section { Title = DefaultSectionTitle };
            sections.Add(current);

            // Build a lookup from prop name -> index inside Shader.* APIs,
            // since MaterialProperty[] order matches the shader's declared
            // property order, but ShaderUtil's index space is also that order.
            int shaderPropCount = shader.GetPropertyCount();

            for (int i = 0; i < properties.Length; i++)
            {
                var prop = properties[i];

                // Drop hidden props entirely — keeps the section count clean
                // when a whole [Header] group is hidden.
                if ((prop.propertyFlags & UnityEngine.Rendering.ShaderPropertyFlags.HideInInspector) != 0)
                    continue;

                // Find this property's shader index by name to query header attribute.
                int shaderIdx = FindShaderPropIndex(shader, shaderPropCount, prop.name);
                string header = (shaderIdx >= 0) ? ExtractHeader(shader, shaderIdx) : null;
                if (!string.IsNullOrEmpty(header))
                {
                    current = new Section { Title = header };
                    sections.Add(current);
                }

                current.Properties.Add(prop);
            }

            // Drop empty sections (a [Header] right before all its props were
            // hidden leaves a zero-prop section).
            sections.RemoveAll(s => s.Properties.Count == 0);
            return sections;
        }

        private static int FindShaderPropIndex(Shader shader, int count, string propName)
        {
            for (int i = 0; i < count; i++)
                if (shader.GetPropertyName(i) == propName)
                    return i;
            return -1;
        }

        // Shader.GetPropertyAttributes returns the verbatim attribute strings
        // (e.g. "Header(Layers)", "Toggle", "Enum(R,0,G,1,B,2,A,3)"). We only
        // care about Header for section grouping.
        private static string ExtractHeader(Shader shader, int propIndex)
        {
            var attrs = shader.GetPropertyAttributes(propIndex);
            if (attrs == null) return null;
            foreach (var a in attrs)
            {
                if (a != null && a.StartsWith("Header(") && a.EndsWith(")"))
                    return a.Substring(7, a.Length - 8);
            }
            return null;
        }

        private void EnsureStyles()
        {
            if (_foldoutStyle == null)
            {
                _foldoutStyle = new GUIStyle(EditorStyles.foldout)
                {
                    fontStyle = FontStyle.Bold,
                };
            }
            if (_headerLabelStyle == null)
            {
                _headerLabelStyle = new GUIStyle(EditorStyles.label)
                {
                    fontStyle = FontStyle.Bold,
                };
            }
            if (_boxStyle == null)
            {
                _boxStyle = new GUIStyle(EditorStyles.helpBox)
                {
                    padding = new RectOffset(8, 6, 4, 4),
                    margin = new RectOffset(0, 0, 2, 2),
                };
            }
        }

        private sealed class Section
        {
            public string Title;
            public readonly List<MaterialProperty> Properties = new List<MaterialProperty>();
        }
    }
}
