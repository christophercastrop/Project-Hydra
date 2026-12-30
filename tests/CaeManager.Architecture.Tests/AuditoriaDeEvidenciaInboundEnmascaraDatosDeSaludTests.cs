using System.Reflection;
using System.Text.Json;
using CaeManager.Application.Common;
using CaeManager.Domain.Auditoria;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Auditing;
using CaeManager.Infrastructure.MultiTenancy;
using CaeManager.Infrastructure.Persistence;
using FluentAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CaeManager.Architecture.Tests;

/// <summary>
/// Lo que <c>AuditoriaInterceptor</c> copia a <c>RegistrosAuditoria</c> de una <see cref="EvidenciaInbound"/> (punto 15 de
/// su comentario de clase: lo que la entidad declara con <see cref="IPropiedadesSensiblesAuditoria"/>). Una evidencia de
/// solo conclusión guarda la aptitud médica del Trabajador (dato de salud) junto a su nombre y su documento de
/// identidad; <c>RegistrosAuditoria</c> la leen <c>/auditoria</c>, Soporte TALVEG y la exportación completa, así que el
/// registro no puede llevar esos valores en claro. Ejecuta el constructor real de registros sobre un <c>ChangeTracker</c>
/// sin conexión, como <see cref="AuditoriaDelCifPropietarioTenantEnmascaraElCifTests"/>.
/// </summary>
public class AuditoriaDeEvidenciaInboundEnmascaraDatosDeSaludTests
{
    private const string Nombre = "Trabajador ficticio de Montajes Moncayo";
    private const string Documento = "00000000T";

    private static readonly string[] Sensibles =
        [nameof(EvidenciaInbound.SujetoNombre), nameof(EvidenciaInbound.SujetoDocumentoIdentidad), nameof(EvidenciaInbound.ConclusionAptitud),
         nameof(EvidenciaInbound.MotivoRechazo), nameof(EvidenciaInbound.CriteriosIncumplidos), nameof(EvidenciaInbound.IdentidadConfirmada)];

    [Fact]
    public void Registrar_una_evidencia_medica_deja_el_registro_sin_la_aptitud_ni_la_identidad_en_claro()
    {
        using var contexto = CrearContexto();
        var evidencia = Medica();
        contexto.EvidenciasInbound.Add(evidencia);

        var registro = Registros(contexto).Should().ContainSingle(r => r.EntidadTipo == nameof(EvidenciaInbound)).Subject;

        registro.Accion.Should().Be("Creado", "control positivo: el alta se audita");
        ComprobarEnmascarado(registro.DatosDespues!, evidencia);
    }

    [Fact]
    public void Borrar_una_evidencia_medica_tampoco_copia_la_aptitud_ni_la_identidad_en_los_datos_anteriores()
    {
        using var contexto = CrearContexto();
        var evidencia = Medica();
        contexto.Attach(evidencia);
        contexto.Remove(evidencia);

        var registro = Registros(contexto).Should().ContainSingle(r => r.EntidadTipo == nameof(EvidenciaInbound)).Subject;

        registro.Accion.Should().Be("Eliminado");
        ComprobarEnmascarado(registro.DatosAntes!, evidencia);
    }

    [Fact]
    public void Rechazar_una_evidencia_medica_no_copia_el_motivo_literal_en_el_registro_de_la_modificacion()
    {
        const string motivo = "Informe médico ficticio: hipoacusia severa";
        using var contexto = CrearContexto();
        var evidencia = Medica();
        contexto.Attach(evidencia);
        evidencia.Rechazar(CausaRechazoEvidenciaInbound.Otro, motivo, Guid.NewGuid(), evidencia.ValidadaEnUtc.AddHours(1));

        var registro = Registros(contexto).Should().ContainSingle(r => r.EntidadTipo == nameof(EvidenciaInbound)).Subject;

        registro.DatosDespues.Should().NotContain(motivo);
        using var datos = JsonDocument.Parse(registro.DatosDespues!);
        datos.RootElement.GetProperty(nameof(EvidenciaInbound.MotivoRechazo)).GetString().Should().Be("***");
        datos.RootElement.TryGetProperty(nameof(EvidenciaInbound.Estado), out _)
            .Should().BeTrue("control positivo: la modificación del estado se audita");
    }

    // El veredicto previo a la copia lleva el mismo motivo literal que la evidencia que materializa: misma regla.
    private const string MotivoVeredicto = "Informe médico ficticio: restricción por patología cardiaca";

    [Fact]
    public void Dar_un_veredicto_de_rechazo_no_copia_el_motivo_literal_en_el_alta()
    {
        using var contexto = CrearContexto();
        var veredicto = VeredictoRechazado();
        contexto.Add(veredicto);

        var registro = Registros(contexto).Should().ContainSingle(r => r.EntidadTipo == nameof(VeredictoInbound)).Subject;

        registro.Accion.Should().Be("Creado", "control positivo: el alta se audita");
        ComprobarMotivoEnmascarado(registro.DatosDespues!);
        using var datos = JsonDocument.Parse(registro.DatosDespues!);
        datos.RootElement.GetProperty(nameof(VeredictoInbound.DocumentoOrigenId)).GetGuid()
            .Should().Be(veredicto.DocumentoOrigenId, "control positivo: lo no sensible sigue en claro");
    }

    [Fact]
    public void Modificar_el_motivo_de_un_veredicto_no_lo_copia_ni_antes_ni_despues()
    {
        const string nuevo = "Otro motivo clínico ficticio";
        using var contexto = CrearContexto();
        var veredicto = VeredictoRechazado();
        contexto.Attach(veredicto);
        // Ningún método del dominio reescribe el motivo; una escritura que se salte el dominio tampoco debe dejarlo en claro.
        contexto.Entry(veredicto).Property(nameof(VeredictoInbound.MotivoRechazo)).CurrentValue = nuevo;

        var registro = Registros(contexto).Should().ContainSingle(r => r.EntidadTipo == nameof(VeredictoInbound)).Subject;

        registro.Accion.Should().Be("Modificado");
        ComprobarMotivoEnmascarado(registro.DatosAntes!);
        ComprobarMotivoEnmascarado(registro.DatosDespues!);
        registro.DatosDespues.Should().NotContain(nuevo);
    }

    [Fact]
    public void Borrar_un_veredicto_de_rechazo_no_copia_el_motivo_en_los_datos_anteriores()
    {
        using var contexto = CrearContexto();
        var veredicto = VeredictoRechazado();
        contexto.Attach(veredicto);
        contexto.Remove(veredicto);

        var registro = Registros(contexto).Should().ContainSingle(r => r.EntidadTipo == nameof(VeredictoInbound)).Subject;

        registro.Accion.Should().Be("Eliminado");
        ComprobarMotivoEnmascarado(registro.DatosAntes!);
    }

    [Fact]
    public void El_alta_de_una_decision_no_copia_en_claro_la_huella_del_sello()
    {
        var huella = HuellaSelloSeguridad.De("sello-de-la-sesion");
        using var contexto = CrearContexto();
        contexto.Add(VeredictoInbound.Validar(
            new VeredictoInbound.Objeto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, Guid.NewGuid(), new DateOnly(2026, 11, 1), null),
            ViaVeredictoInbound.Manual, Guid.NewGuid(), new DateTime(2026, 12, 10, 18, 0, 0, DateTimeKind.Utc), selloAutorSha256: huella));

        var registro = Registros(contexto).Should().ContainSingle(r => r.EntidadTipo == nameof(VeredictoInbound)).Subject;

        registro.DatosDespues.Should().NotContain(huella);
        using var datos = JsonDocument.Parse(registro.DatosDespues!);
        datos.RootElement.GetProperty(nameof(VeredictoInbound.SelloAutorSha256)).GetString().Should().Be("***");
    }

    private static void ComprobarMotivoEnmascarado(string json)
    {
        json.Should().NotContain(MotivoVeredicto);
        using var datos = JsonDocument.Parse(json);
        datos.RootElement.GetProperty(nameof(VeredictoInbound.MotivoRechazo)).GetString().Should().Be("***");
    }

    private static VeredictoInbound VeredictoRechazado() => VeredictoInbound.Rechazar(
        new VeredictoInbound.Objeto(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, Guid.NewGuid(),
            new DateOnly(2026, 11, 1), null),
        ViaVeredictoInbound.Manual, CausaRechazoEvidenciaInbound.Otro, MotivoVeredicto, Guid.NewGuid(),
        new DateTime(2026, 12, 10, 18, 0, 0, DateTimeKind.Utc));

    private static void ComprobarEnmascarado(string json, EvidenciaInbound evidencia)
    {
        json.Should().NotContain(Nombre).And.NotContain(Documento);
        using var datos = JsonDocument.Parse(json);
        foreach (var propiedad in Sensibles)
            datos.RootElement.GetProperty(propiedad).GetString().Should().Be("***", propiedad);
        datos.RootElement.GetProperty(nameof(EvidenciaInbound.FechaEmision)).GetString().Should().Be("***");
        datos.RootElement.GetProperty(nameof(EvidenciaInbound.FechaVencimiento)).GetString().Should().Be("***");
        datos.RootElement.GetProperty(nameof(EvidenciaInbound.TipoDocumentoId)).GetGuid()
            .Should().Be(evidencia.TipoDocumentoId, "control positivo: lo no sensible sigue en claro");
        datos.RootElement.GetProperty(nameof(EvidenciaInbound.SoloConclusionAptitud)).GetBoolean().Should().BeTrue();
    }

    private static EvidenciaInbound Medica() => EvidenciaInbound.Registrar(
        new EvidenciaInbound.Procedencia(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), Guid.NewGuid(),
        new EvidenciaInbound.Sujeto(Guid.NewGuid(), Nombre, Documento),
        new DateOnly(2026, 11, 1), null, soloConclusionAptitud: true, ConclusionAptitud.NoApto, new EvidenciaInbound.ArchivoCopiado("tenant/apto.pdf", new string('a', 64)),
        Guid.NewGuid(), new DateTime(2026, 11, 10, 9, 30, 0, DateTimeKind.Utc));

    private static List<RegistroAuditoria> Registros(CaeManagerDbContext contexto)
    {
        var metodo = typeof(AuditoriaInterceptor).GetMethod("ConstruirRegistros", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (List<RegistroAuditoria>)metodo.Invoke(null, [contexto, ActorAuditoria.Normal(Guid.NewGuid())])!;
    }

    private static CaeManagerDbContext CrearContexto() => new(
        new DbContextOptionsBuilder<CaeManagerDbContext>()
            .UseNpgsql("Host=localhost;Database=solo-para-construir-el-modelo;Username=x;Password=x").Options,
        new EphemeralDataProtectionProvider(), new TenantActualAmbiental { TenantId = Guid.NewGuid() });
}
