namespace PreySense.Frontend.Services;

internal static partial class UiText
{
    private static void AddLightingDirections()
    {
        Direction(Chinese, "方向", "上", "下", "水平", "垂直");
        Direction(Hindi, "दिशा", "ऊपर", "नीचे", "क्षैतिज", "लंबवत");
        Direction(Spanish, "Dirección", "Arriba", "Abajo", "Horizontal", "Vertical");
        Direction(French, "Direction", "Haut", "Bas", "Horizontal", "Vertical");
        Direction(Turkish, "Yön", "Yukarı", "Aşağı", "Yatay", "Dikey");
        Chinese["Sync All LEDs"] = "同步所有 LED";
        Hindi["Sync All LEDs"] = "सभी LED सिंक करें";
        Spanish["Sync All LEDs"] = "Sincronizar todos los LED";
        French["Sync All LEDs"] = "Synchroniser toutes les LED";
        Turkish["Sync All LEDs"] = "Tüm LED'leri eşitle";
        Chinese[WindowsLighting] = "Windows 动态照明";
        Hindi[WindowsLighting] = "Windows डायनेमिक लाइटिंग";
        Spanish[WindowsLighting] = "Iluminación dinámica de Windows";
        French[WindowsLighting] = "Éclairage dynamique Windows";
        Turkish[WindowsLighting] = "Windows Dinamik Aydınlatma";
        Chinese[WindowsLightingHint] = "键盘和顶盖徽标将跟随 Windows 设置 > 个性化 > 动态照明 中设置的效果、颜色、亮度和速度。如果在 Windows 中关闭了动态照明，将使用你保存的 PreySense Pro 灯光。";
        Hindi[WindowsLightingHint] = "कीबोर्ड और ढक्कन का लोगो Windows सेटिंग्स > वैयक्तिकरण > डायनेमिक लाइटिंग में सेट किए गए इफ़ेक्ट, रंग, चमक और गति का पालन करते हैं। यदि Windows में डायनेमिक लाइटिंग बंद है, तो आपकी सहेजी गई PreySense Pro लाइटिंग उपयोग होती है।";
        Spanish[WindowsLightingHint] = "El teclado y el logotipo de la tapa siguen el efecto, el color, el brillo y la velocidad configurados en Configuración de Windows > Personalización > Iluminación dinámica. Si la iluminación dinámica está desactivada en Windows, se usa la iluminación guardada de PreySense.";
        French[WindowsLightingHint] = "Le clavier et le logo du capot suivent l'effet, la couleur, la luminosité et la vitesse définis dans Paramètres Windows > Personnalisation > Éclairage dynamique. Si l'éclairage dynamique est désactivé dans Windows, votre éclairage PreySense Pro enregistré est utilisé.";
        Turkish[WindowsLightingHint] = "Klavye ve kapak logosu, Windows Ayarları > Kişiselleştirme > Dinamik Aydınlatma'da ayarlanan efekt, renk, parlaklık ve hızı izler. Windows'ta Dinamik Aydınlatma kapalıysa kayıtlı PreySense Pro aydınlatmanız kullanılır.";
    }

    private const string WindowsLighting = "Windows Dynamic Lighting";
    private const string WindowsLightingHint = "The keyboard and lid logo follow the effect, color, brightness and speed set in Windows Settings > Personalization > Dynamic Lighting. If Dynamic Lighting is turned off in Windows, your saved PreySense Pro lighting is used.";

    private static void Direction(Dictionary<string, string> table, string direction, string up, string down,
        string horizontal, string vertical)
    {
        table["Direction"] = direction;
        table["Up"] = up;
        table["Down"] = down;
        table["Horizontal"] = horizontal;
        table["Vertical"] = vertical;
    }
}
