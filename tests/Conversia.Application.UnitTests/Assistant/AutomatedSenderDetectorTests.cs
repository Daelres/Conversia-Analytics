using Conversia.Application.Assistant;

namespace Conversia.Application.UnitTests.Assistant;

public class AutomatedSenderDetectorTests
{
    private static readonly DateTime T0 = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    private static DetectorMessage In(string? text, int seconds = 0, string? type = "text")
        => new(true, type, text, T0.AddSeconds(seconds));

    private static DetectorMessage Out(string? text, int seconds = 0, string? type = "text")
        => new(false, type, text, T0.AddSeconds(seconds));

    [Fact]
    public void BuiltInPhrases_Is_Exposed_And_NonEmpty()
        => Assert.NotEmpty(AutomatedSenderDetector.BuiltInPhrases);

    [Theory]
    [InlineData("Este es un Mensaje Automático, pronto te contactamos.")]
    [InlineData("RESPUESTA AUTOMÁTICA del sistema")]
    [InlineData("Por favor no responda a este mensaje")]
    [InlineData("Gracias por comunicarte con Clínica Láser")]
    [InlineData("Soy un bot de atención")]
    [InlineData("Para darte de baja responde STOP")]
    [InlineData("Responde el número 1 para ventas")]
    [InlineData("Escribe 2 para soporte")]
    public void AutoReplyPhrase_Flags_Normalized_Latest_Delivery_Inbound(string text)
    {
        var reason = AutomatedSenderDetector.Detect([Out("Hola", 0), In(text, 5)], []);

        Assert.Equal("auto_reply_phrase", reason);
    }

    [Fact]
    public void AutoReplyPhrase_Only_Checks_Inbound_Messages_After_Last_Outbound()
    {
        var messages = new[]
        {
            In("Este es un mensaje automático", 0),
            Out("Hola, ¿en qué te ayudamos?", 10),
            In("Vi la promoción, ¿cuánto cuesta?", 20),
        };

        Assert.Null(AutomatedSenderDetector.Detect(messages, []));
    }

    [Theory]
    [InlineData("¿Es una respuesta automática?")]
    [InlineData("¿esto es un mensaje automático?")]
    [InlineData("No soy un bot, soy Laura")]
    [InlineData("No es un mensaje automático, te escribo yo")]
    [InlineData("Gracias por comunicarte conmigo")]
    [InlineData("Si me envía 2 opciones de horario mejor")]
    public void A_Real_Customer_Talking_About_Bots_Or_Numbers_Is_Not_Flagged(string text)
        => Assert.Null(AutomatedSenderDetector.Detect([Out("Hola, ¿en qué te ayudo?", 0), In(text, 30)], []));

    [Fact]
    public void A_Real_Customer_Answering_Quickly_With_Short_Words_Is_Not_Flagged()
    {
        var messages = new[]
        {
            Out("¿Te sirve el martes?", 0),
            In("Ok", 1),
            Out("¿A las 3 pm?", 10),
            In("Sí", 12),
        };

        Assert.Null(AutomatedSenderDetector.Detect(messages, []));
    }

    [Fact]
    public void Real_Customer_Question_Is_Not_Flagged()
        => Assert.Null(AutomatedSenderDetector.Detect([In("vi la promoción, ¿cuánto cuesta?", 10)], []));

    [Fact]
    public void CompanyPhrase_Flags_Plain_And_Regex_Patterns()
    {
        Assert.Equal("company_phrase", AutomatedSenderDetector.Detect(
            [In("Bienvenido a nuestro canal corporativo", 5)],
            ["canal corporativo"]));

        Assert.Equal("company_phrase", AutomatedSenderDetector.Detect(
            [In("Código de verificación: 9812", 5)],
            ["re:codigo de verificacion"]));
    }

    [Fact]
    public void CompanyPhrase_Does_Not_Flag_Unmatched_Text()
        => Assert.Null(AutomatedSenderDetector.Detect(
            [In("Quiero agendar una cita", 5)],
            ["canal corporativo", "re:^menu principal$"]));

    [Fact]
    public void FastReplies_Flags_Two_Text_Replies_Within_Three_Seconds_Of_Outbound()
    {
        var messages = new[]
        {
            Out("Hola", 0),
            In("Recibimos tu mensaje, pronto te atendemos", 1),
            Out("¿Cómo te ayudamos?", 10),
            In("Recibimos tu mensaje, pronto te atendemos", 13),
        };

        Assert.Equal("fast_replies", AutomatedSenderDetector.Detect(messages, []));
    }

    [Fact]
    public void FastReplies_Ignores_Button_And_Interactive_Replies_And_Slow_Replies()
    {
        var buttonReplies = new[]
        {
            Out("Elige", 0),
            In("Opción 1", 1, type: "button"),
            Out("Confirmado", 5),
            In("Sí", 6, type: "interactive"),
        };
        Assert.Null(AutomatedSenderDetector.Detect(buttonReplies, []));

        var slowReplies = new[]
        {
            Out("Hola", 0),
            In("Hola", 4),
            Out("¿Cómo te ayudamos?", 10),
            In("Bien", 14),
        };
        Assert.Null(AutomatedSenderDetector.Detect(slowReplies, []));
    }

    [Fact]
    public void RepeatedText_Flags_Three_Identical_Normalized_Inbound_Texts_Of_At_Least_15_Chars()
    {
        var messages = new[]
        {
            In("Nuestro horario de atención es lunes a viernes", 0),
            Out("Hola", 5),
            In("  Nuestro   horario de atención es lunes a viernes ", 10),
            Out("¿Hola?", 15),
            In("nuestro horario de atencion es lunes a viernes", 20),
        };

        Assert.Equal("repeated_text", AutomatedSenderDetector.Detect(messages, []));
    }

    [Fact]
    public void RepeatedText_Ignores_Short_Texts_Like_Hola_Three_Times()
    {
        var messages = new[]
        {
            In("hola", 0),
            Out("Hola", 5),
            In("Hola", 10),
            Out("¿En qué te ayudo?", 15),
            In("hola", 20),
        };

        Assert.Null(AutomatedSenderDetector.Detect(messages, []));
    }

    [Fact]
    public void First_Match_Wins_In_Rule_Order()
    {
        var messages = new[]
        {
            Out("Hola", 0),
            In("Soy un bot, bienvenido", 1),
            Out("Hola 2", 5),
            In("Soy un bot, bienvenido", 6),
            Out("Hola 3", 10),
            In("Soy un bot, bienvenido", 11),
        };

        Assert.Equal("auto_reply_phrase", AutomatedSenderDetector.Detect(messages, ["bienvenido"]));
    }
}
