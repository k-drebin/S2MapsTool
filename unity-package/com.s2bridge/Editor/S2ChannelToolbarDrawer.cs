using UnityEditor;
using UnityEngine;

namespace S2Bridge
{
    /// <summary>
    /// Material property drawer that renders an int float (0..3) as a row
    /// of R/G/B/A toggle buttons. Apply in shader with
    /// `[ChannelToolbar] g_flVertexChannel ("Vertex Channel", Float) = 0`.
    /// User requested "R,G,B,A buttons with ticks" rather than a dropdown
    /// or slider — this is the literal toolbar version.
    /// </summary>
    public sealed class ChannelToolbarDrawer : MaterialPropertyDrawer
    {
        private static readonly GUIContent[] Channels =
        {
            new GUIContent("R"),
            new GUIContent("G"),
            new GUIContent("B"),
            new GUIContent("A"),
        };

        public override float GetPropertyHeight(MaterialProperty prop, string label, MaterialEditor editor)
        {
            return EditorGUIUtility.singleLineHeight + 2f;
        }

        public override void OnGUI(Rect position, MaterialProperty prop, GUIContent label, MaterialEditor editor)
        {
            if (prop.propertyType != UnityEngine.Rendering.ShaderPropertyType.Float
                && prop.propertyType != UnityEngine.Rendering.ShaderPropertyType.Range
                && prop.propertyType != UnityEngine.Rendering.ShaderPropertyType.Int)
            {
                EditorGUI.LabelField(position, label.text, "[ChannelToolbar] requires a Float/Int property.");
                return;
            }

            int current = Mathf.Clamp(Mathf.RoundToInt(prop.floatValue), 0, 3);

            EditorGUI.BeginChangeCheck();
            Rect contentRect = EditorGUI.PrefixLabel(position, label);
            int next = GUI.Toolbar(contentRect, current, Channels, EditorStyles.miniButton);
            if (EditorGUI.EndChangeCheck())
            {
                prop.floatValue = next;
            }
        }
    }
}
