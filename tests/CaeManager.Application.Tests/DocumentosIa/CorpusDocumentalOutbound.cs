namespace CaeManager.Application.Tests.DocumentosIa;

internal sealed record DocumentoSinteticoOutbound(string TipoSolicitado, string Texto);

/// <summary>
/// Entradas sintéticas de QA-1: el A1 de otra persona (E1), la carpeta de esa persona (E17),
/// una póliza presentada como formación y certificados de formación para el cotejo.
/// Las demás entradas se añadirán con la ficha que las use.
/// </summary>
internal static class CorpusDocumentalOutbound
{
    public const string NombreTrabajador = "Jürgen Müller-Schmidt";
    public const string NombreTrabajadorTransliterado = "MUELLER SCHMIDT, JUERGEN";
    public const string NombreDeOtraPersona = "Petra Muster";
    public const string EmisionIso = "2026-02-10";
    public static readonly DateOnly Emision = new(2026, 2, 10);

    public static DocumentoSinteticoOutbound E1A1DeOtraPersona { get; } = new("A1", $"""
        A1 — Bescheinigung über die anzuwendenden Rechtsvorschriften
        Versicherte Person: {NombreDeOtraPersona}
        Geburtsdatum: 21.04.1988
        Arbeitgeber: Muster Montagen GmbH
        Ausgestellt am: 10.02.2026
        Unterschrift: Prüfstelle Demo
        """);

    public static DocumentoSinteticoOutbound PolizaEnLugarDeFormacion { get; } = new("Formación", $"""
        Póliza de seguro
        Fahrzeug: LKW-DEMO-02
        Versicherter Fahrer: {NombreTrabajadorTransliterado}
        Ausgestellt am: 10.02.2026
        Unterschrift: Versicherung Demo
        """);

    public static (DocumentoSinteticoOutbound A1, DocumentoSinteticoOutbound Formacion) E17CarpetaDeOtraPersona { get; } = (
        E1A1DeOtraPersona, CertificadoFormacion(NombreDeOtraPersona));

    public static DocumentoSinteticoOutbound CertificadoFormacion(string nombre, bool conFirma = true) => new("Formación", $"""
        Bescheinigung über die Arbeitsschutzschulung
        Teilnehmende Person: {nombre}
        Ausgestellt am: 10.02.2026
        Unterschrift: {(conFirma ? "Prüfstelle Demo" : "")}
        """);
}
