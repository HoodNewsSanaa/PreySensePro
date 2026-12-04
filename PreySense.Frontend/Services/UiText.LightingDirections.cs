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
        Chinese["Lid logo light"] = "顶盖徽标灯";
        Hindi["Lid logo light"] = "ढक्कन लोगो लाइट";
        Spanish["Lid logo light"] = "Luz del logotipo de la tapa";
        French["Lid logo light"] = "Éclairage du logo du capot";
        Turkish["Lid logo light"] = "Kapak logosu ışığı";
        Chinese["Solid color"] = "纯色";
        Hindi["Solid color"] = "ठोस रंग";
        Spanish["Solid color"] = "Color sólido";
        French["Solid color"] = "Couleur unie";
        Turkish["Solid color"] = "Düz renk";
        Chinese["Rainbow"] = "彩虹";
        Hindi["Rainbow"] = "इंद्रधनुष";
        Spanish["Rainbow"] = "Arcoíris";
        French["Rainbow"] = "Arc-en-ciel";
        Turkish["Rainbow"] = "Gökkuşağı";
        Chinese["Wave"] = "波浪";
        Hindi["Wave"] = "लहर";
        Spanish["Wave"] = "Onda";
        French["Wave"] = "Vague";
        Turkish["Wave"] = "Dalga";
        Chinese["Wheel"] = "色轮";
        Hindi["Wheel"] = "चक्र";
        Spanish["Wheel"] = "Rueda";
        French["Wheel"] = "Roue";
        Turkish["Wheel"] = "Çark";
        Chinese["Gradient"] = "渐变";
        Hindi["Gradient"] = "ग्रेडिएंट";
        Spanish["Gradient"] = "Degradado";
        French["Gradient"] = "Dégradé";
        Turkish["Gradient"] = "Gradyan";
        Chinese["Match my Windows accent color"] = "使用 Windows 主题色";
        Hindi["Match my Windows accent color"] = "मेरा Windows एक्सेंट रंग उपयोग करें";
        Spanish["Match my Windows accent color"] = "Usar mi color de énfasis de Windows";
        French["Match my Windows accent color"] = "Utiliser ma couleur d'accentuation Windows";
        Turkish["Match my Windows accent color"] = "Windows vurgu rengimi kullan";
        Chinese["Second color"] = "第二种颜色";
        Hindi["Second color"] = "दूसरा रंग";
        Spanish["Second color"] = "Segundo color";
        French["Second color"] = "Deuxième couleur";
        Turkish["Second color"] = "İkinci renk";
        Chinese[WindowsLightingHereHint] = "键盘和顶盖徽标使用 Windows 动态照明设置，可在此处设置（此笔记本上 Windows 会将自己的动态照明页面显示为灰色）。Fn 灯光键可调节其亮度。如果在 Windows 中关闭了动态照明，将使用你保存的 PreySense Pro 灯光。";
        Hindi[WindowsLightingHereHint] = "कीबोर्ड और ढक्कन का लोगो Windows की डायनेमिक लाइटिंग सेटिंग्स का उपयोग करते हैं, जिन्हें यहाँ सेट करें (इस लैपटॉप पर Windows अपना डायनेमिक लाइटिंग पेज धूसर कर देता है)। Fn लाइटिंग कुंजियाँ इसकी चमक बदलती हैं। यदि Windows में डायनेमिक लाइटिंग बंद है, तो आपकी सहेजी गई PreySense Pro लाइटिंग उपयोग होती है।";
        Spanish[WindowsLightingHereHint] = "El teclado y el logotipo de la tapa usan la configuración de Iluminación dinámica de Windows, que se ajusta aquí (en este portátil Windows deshabilita su propia página de Iluminación dinámica). Las teclas Fn de iluminación cambian su brillo. Si la iluminación dinámica está desactivada en Windows, se usa la iluminación guardada de PreySense Pro.";
        French[WindowsLightingHereHint] = "Le clavier et le logo du capot utilisent les paramètres d'éclairage dynamique de Windows, réglables ici (Windows grise sa propre page Éclairage dynamique sur cet ordinateur portable). Les touches Fn d'éclairage changent sa luminosité. Si l'éclairage dynamique est désactivé dans Windows, votre éclairage PreySense Pro enregistré est utilisé.";
        Turkish[WindowsLightingHereHint] = "Klavye ve kapak logosu, burada ayarlanan Windows Dinamik Aydınlatma ayarlarını kullanır (Windows bu dizüstü bilgisayarda kendi Dinamik Aydınlatma sayfasını griye çevirir). Fn aydınlatma tuşları parlaklığını değiştirir. Windows'ta Dinamik Aydınlatma kapalıysa kayıtlı PreySense Pro aydınlatmanız kullanılır.";
    }

    private const string WindowsLighting = "Windows Dynamic Lighting";
    private const string WindowsLightingHereHint = "The keyboard and lid logo use Windows' Dynamic Lighting settings, set here (Windows greys out its own Dynamic Lighting page on this laptop). The Fn lighting keys change its brightness. If Dynamic Lighting is turned off in Windows, your saved PreySense Pro lighting is used.";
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
