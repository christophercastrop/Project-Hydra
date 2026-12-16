using System.Security.Cryptography;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class LecturaInboundBajoRuntimeTests
{
    [Fact]
    public async Task Apertura_sombra_conserva_la_traza_y_la_revocacion_y_limita_la_lectura_a_la_Empresa()
    {
        await using var tec = Contexto(_contratista.Id);
        var original = new byte[] { 1, 2, 3 };
        await SembrarLecturaRlcAsync(original);
        var tipo = await tec.TiposDocumento.SingleAsync(t => t.Id == _tipoDeEmpresa);

        await using var db = ContextoQueEjecuta(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(db);
        var apertura = await lector.AperturaSombraAsync(_vigente.Id, _deEmpresa);
        apertura.Should().NotBeNull();
        var (archivo, lectura) = apertura!.Value;
        archivo.TenantPropietarioId.Should().Be(_contratista.Id);
        archivo.DocumentoId.Should().Be(_deEmpresa);
        lectura.Should().NotBeNull();
        lectura!.HuellaSha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(original)));
        lectura.Periodo.Should().Be("2026-11");
        lectura.Perfil.Should().Be(PerfilDocumentoOficial.Rlc);
        lectura.TenantTecId.Should().Be(_contratista.Id);
        lectura.DocumentoId.Should().Be(_deEmpresa);
        lectura.Emision.Should().Be(_hoy);
        lectura.Confianza.Should().Be(NivelConfianzaDocumental.FirmaValida);
        lectura.Cotejo.Should().Be(ResultadoCotejoDocumentoOficial.Coincide);
        lectura.AnalizadaEnUtc.Kind.Should().Be(DateTimeKind.Utc);
        (await AccesosEnElTenantPropietarioAsync()).Should().ContainSingle().Which.DocumentoId.Should().Be(_deEmpresa);

        (await lector.AperturaSombraAsync(_vigente.Id, _deContraparte)).Should().BeNull();
        (await lector.AperturaSombraAsync(_vigente.Id, _salud)).Should().BeNull();
        var trabajador = await lector.AperturaSombraAsync(_vigente.Id, _deTrabajador);
        trabajador!.Value.Lectura.Should().BeNull();
        tipo.EstablecerPerfilDocumentoOficial(PerfilDocumentoOficial.Rnt);
        await tec.SaveChangesAsync();
        (await lector.AperturaSombraAsync(_vigente.Id, _deEmpresa))!.Value.Lectura.Should().BeNull();

        var consentimiento = await tec.ConsentimientosLecturaDocumental.SingleAsync(c => c.Id == _consentimiento);
        consentimiento.Revocar(_usuarioContratista, DateTime.UtcNow);
        await tec.SaveChangesAsync();
        (await lector.AperturaSombraAsync(_vigente.Id, _deEmpresa)).Should().BeNull();
        (await AccesosEnElTenantPropietarioAsync()).Should().HaveCount(3);
    }

    private async Task SembrarLecturaRlcAsync(byte[] original)
    {
        await using var tec = Contexto(_contratista.Id);
        var tipo = await tec.TiposDocumento.SingleAsync(t => t.Id == _tipoDeEmpresa);
        tipo.EstablecerPerfilDocumentoOficial(PerfilDocumentoOficial.Rlc);
        tec.VerificacionesDocumentoOficial.Add(new VerificacionDocumentoOficial(_deEmpresa, PerfilDocumentoOficial.Rlc,
            NivelConfianzaDocumental.FirmaValida, "reservado", "B12345678", "Razón social", _hoy, "2026-11",
            ResultadoCotejoDocumentoOficial.Coincide, DecisionValidacionOficial.RevisionRequerida, "Revisar", original));
        await tec.SaveChangesAsync();
    }

    [Theory]
    [InlineData("autor")]
    [InlineData("actor")]
    [InlineData("salud")]
    public async Task Apertura_sombra_recomprueba_la_autoria_y_la_sensibilidad_tras_la_traza(string cambio)
    {
        await SembrarLecturaRlcAsync([1, 2, 3]);
        await using var conexion = new NpgsqlConnection(_cadena);
        await conexion.OpenAsync();
        // Intercalar el cambio de forma determinista entre la comprobación de X-1 y la lectura de señales.
        await EjecutarSinTransaccionAsync(conexion, """
            CREATE FUNCTION public.cambiar_al_abrir() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF TG_ARGV[0] = 'salud' THEN
                    UPDATE public."TiposDocumento" SET "Sensibilidad" = 'CategoriaEspecialSalud'
                     WHERE "TenantId" = NEW."TenantId" AND "PerfilDocumentoOficial" = 'Rlc';
                ELSIF TG_ARGV[0] = 'autor' THEN
                    UPDATE public."Documentos" SET "SubidoPorUsuarioId" = NEW."UsuarioId"
                     WHERE "TenantId" = NEW."TenantId" AND "Id" = NEW."DocumentoId";
                ELSE
                    UPDATE public."Documentos" SET "SubidoPorActorRealUsuarioId" = NEW."UsuarioId"
                     WHERE "TenantId" = NEW."TenantId" AND "Id" = NEW."DocumentoId";
                END IF;
                RETURN NEW;
            END;
            $$;
            CREATE TRIGGER cambiar_al_abrir AFTER INSERT ON public."AccesosLecturaInbound"
            FOR EACH ROW WHEN (NEW."Tipo" = 'Apertura') EXECUTE FUNCTION public.cambiar_al_abrir('CAMBIO');
            """.Replace("CAMBIO", cambio, StringComparison.Ordinal));
        await using var db = ContextoQueEjecuta(_lector.Id, _usuarioLector);
        var apertura = await new LectorDocumentosInboundEnBase(db).AperturaSombraAsync(_vigente.Id, _deEmpresa);
        apertura.Should().NotBeNull();
        apertura!.Value.Lectura.Should().BeNull();
        (await AccesosEnElTenantPropietarioAsync()).Should().ContainSingle().Which.DocumentoId.Should().Be(_deEmpresa);
    }

    [Fact]
    public async Task Apertura_sombra_no_admite_transaccion_ni_ejecucion_runtime_sin_consumidor()
    {
        await using var db = ContextoQueEjecuta(_lector.Id, _usuarioLector);
        var lector = new LectorDocumentosInboundEnBase(db);
        var abrir = () => lector.AperturaSombraAsync(_vigente.Id, _deEmpresa);
        await using (var tx = await db.Database.BeginTransactionAsync())
            await abrir.Should().ThrowAsync<InvalidOperationException>();
        using (var ambiente = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled))
            await abrir.Should().ThrowAsync<InvalidOperationException>();

        await using var runtime = Contexto(_lector.Id, _usuarioLector);
        var sinPermiso = () => new LectorDocumentosInboundEnBase(runtime).AperturaSombraAsync(_vigente.Id, _deEmpresa);
        (await sinPermiso.Should().ThrowAsync<PostgresException>()).Which.SqlState.Should().Be("42501");
        (await AccesosEnElTenantPropietarioAsync()).Should().BeEmpty();
    }
}
