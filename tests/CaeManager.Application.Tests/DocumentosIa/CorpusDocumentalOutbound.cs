using CaeManager.Application.DocumentosIa.ValidacionPrevia;

namespace CaeManager.Application.Tests.DocumentosIa;

internal sealed record DocumentoSinteticoOutbound(string TipoSolicitado, string Texto);

/// <summary>Entradas sintéticas de QA-1. Los casos E referencian el catálogo de fallos del piloto Outbound.</summary>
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

    public static DocumentoSinteticoOutbound E2SeguroComoPermiso { get; } = new("Permiso de circulación", $"""
        Kfz-Versicherungsschein
        Fahrzeug: LKW-DEMO-02
        Versicherter Fahrer: {NombreTrabajadorTransliterado}
        Ausgestellt am: 10.02.2026
        Unterschrift: Versicherung Demo
        """);

    public static (DocumentoSinteticoOutbound Factura, DateOnly FechaPresentacion) E3FacturaDeOtroPeriodo { get; } = (
        new("Justificante de pago del seguro de responsabilidad civil", """
            Rechnung — Betriebshaftpflicht
            Versicherungszeitraum: 01.01.2025 bis 31.12.2025
            """),
        new(2026, 2, 10));

    public static DocumentoSinteticoOutbound E4ReglamentoSinFecha { get; } = new("Evaluación de riesgos", """
        Betriebsordnung — Werkstatt Demo
        Zugang zur Werkstatt nur mit Schutzschuhen.
        Unterschrift: Betriebsleitung Demo
        """);

    public static DocumentoSinteticoOutbound E5NombramientoSinObra { get; } = new("Nombramiento de recurso preventivo", """
        Se designa a Nora Prueba como recurso preventivo.
        Fecha de designación: 10/02/2026.
        """);

    public static DocumentoSinteticoOutbound E6FichaTecnicaSinFirma { get; } = new("Ficha técnica", """
        Technisches Datenblatt
        Fahrzeug: LKW-DEMO-06
        Ausgestellt am: 10.02.2026
        Unterschrift:
        """);

    public static DocumentoSinteticoOutbound E7DeclaracionSoloDeLaGrua { get; } = new("Declaración CE del conjunto camión y grúa", """
        EU-Konformitätserklärung
        Gegenstand der Erklärung: Ladekran DEMO-KRAN-07
        """);

    public static DocumentoSinteticoOutbound E8FormacionDeGrua { get; } = new("Formación preventiva de oficio", """
        Teilnahmebescheinigung — Bedienung von Ladekränen
        Kursdauer: 8 Stunden
        """);

    public static DocumentoSinteticoOutbound E9PagoAMutua { get; } = new("Justificante de pago del seguro de accidentes", """
        Zahlungsbeleg — Beitrag zur Berufsgenossenschaft
        Abrechnungszeitraum: Januar 2026
        """);

    public static DocumentoSinteticoOutbound[] E10DocumentosParaRevisar() =>
    [
        new("Recibo del seguro", "Versicherungsbestätigung für die Firma Muster Montagen GmbH."),
        new("Certificado de aptitud laboral", "Aptitud de Nora Prueba. Válida hasta el 09/02/2026."),
        new("Certificado de aptitud laboral", "Nora Prueba: apta con restricciones para trabajo en altura."),
        new("Formación preventiva de oficio", "Teilnahme an der allgemeinen Sicherheitsunterweisung."),
        new("Conclusión de aptitud individual", """
            Informe médico colectivo de prueba
            Nora Prueba: resultado clínico sintético A.
            Petra Muster: resultado clínico sintético B.
            """),
    ];

    public static (DocumentoSinteticoOutbound A1, DateOnly FechaEntrada) E11EntradaAnteriorAlA1 { get; } = (
        new("A1", """
            A1 — Versicherte Person: Jürgen Müller-Schmidt
            Gültigkeitszeitraum: 08.12.2026 bis 20.12.2026
            """),
        new(2026, 12, 7));

    public static (string Nombre, string Modalidad, DocumentoSinteticoOutbound DocumentoAportado) E12DesplazamientoSinDocumentos { get; } = (
        NombreTrabajador, "Extranjero", CertificadoFormacion(NombreTrabajadorTransliterado));

    public static DocumentoSinteticoOutbound[] E13ExpedienteConDatosDispares() =>
    [
        new("Plan de seguridad y salud", "Obra Demo 13. Dirección facultativa: Nora Prueba. NIF: NIF-DEMO-A."),
        new("Acta de aprobación", "Obra Demo 13. Dirección facultativa: Petra Muster. Representante: [en blanco]."),
        new("Apertura del centro de trabajo", "Obra Demo 13. Identificador de la Empresa contratista: REG-DEMO-B."),
        new("Libro de subcontratación", "Obra Demo 13. Solicitud registrada, sin habilitación."),
    ];

    public const string E14CuerpoConImagenEnLinea = "<p>Adjunto el documento.</p><img src=\"cid:imagen-e14\">";

    public static DocumentoSinteticoOutbound E15ManipuladoraComoCarretilla { get; } = new("Ficha técnica de carretilla", """
        Technisches Datenblatt
        Maschinenart: Teleskoplader
        Kennung: DEMO-15
        """);

    public static (DocumentoSinteticoOutbound A1, DocumentoSinteticoOutbound Identidad) E16IdentificadoresDistintos { get; } = (
        new("A1", "Versicherte Person: Jürgen Müller-Schmidt. Persönliche Kennung: A1-DEMO-16."),
        new("Documento de identidad", "Name: Jürgen Müller-Schmidt. Ausweisnummer: ID-DEMO-16."));

    public static (DocumentoSinteticoOutbound A1, DocumentoSinteticoOutbound Formacion) E17CarpetaDeOtraPersona { get; } = (
        E1A1DeOtraPersona, CertificadoFormacion(NombreDeOtraPersona));

    public static DocumentoSinteticoOutbound CertificadoFormacion(
        string nombre, string fecha = "10.02.2026", string firma = "Prüfstelle Demo") => new("Formación", $"""
        Bescheinigung über die Arbeitsschutzschulung
        Teilnehmende Person: {nombre}
        Ausgestellt am: {fecha}
        Unterschrift: {firma}
        """);

    public static readonly DatosFormatoValidacionPrevia PdfDeUnaPagina = new(900, true, true, true, 1);
    public static readonly DatosFormatoValidacionPrevia PdfQueNoAbre = new(900, true, true, false, 0);
    public static readonly DatosFechaValidacionPrevia VencimientoEnLaFechaDePresentacion = new(Emision, true, Emision);
    public static readonly DatosFechaValidacionPrevia E10AptitudCaducada = new(new DateOnly(2026, 2, 9), true, Emision);
}
