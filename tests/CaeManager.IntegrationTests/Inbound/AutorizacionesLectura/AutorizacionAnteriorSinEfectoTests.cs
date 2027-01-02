using CaeManager.Domain.Documentos;
using CaeManager.Domain.Empresas;
using CaeManager.Domain.Inbound.AutorizacionesLectura;
using CaeManager.Domain.Inbound.ConsentimientoLectura;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.PerfilesTrabajador;
using CaeManager.Domain.Inbound.Senales;
using CaeManager.Domain.Trabajadores;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using CaeManager.Infrastructure.Inbound.Persistence;
using CaeManager.Infrastructure.Inbound.Senales;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class ConsentimientoLecturaCommandsBajoRuntimeTests
{
    [Fact]
    public async Task La_autorizacion_anterior_por_contrato_no_habilita_documentos_asignaciones_ni_la_senal_del_perfil()
    {
        // E14. El Perfil del Trabajador se lee directamente con app_inbound_perfiles_del_contrato, bajo la identidad
        // propietaria con el contexto firmado del Tenant TCE (como LecturaInboundBajoRuntimeTests.Perfiles): el runtime
        // todavía no tiene EXECUTE sobre ella, pero la función es SECURITY DEFINER y toma Tenant y usuario del contexto
        // firmado, así que decide igual. La señal PerfilTrabajadorCambiado, que comparte el predicado, se comprueba además.
        // El segundo Tenant TEC aún no ha consentido ni confirmado a ningún Tenant TCE.
        ContratoAcceso contrato;
        await using (var tce = Contexto(_tce.Id))
        {
            var referencia = await tce.ContratosAcceso.SingleAsync(c => c.Id == _contrato);
            var contraparte = Empresa.CrearComoContraparte("Otra Empresa contratista", "B10380202");
            tce.Empresas.Add(contraparte);
            contrato = ContratoAcceso.Crear(referencia.ClienteEmpresarialId, referencia.CentroId, contraparte.Id, _hoy, null, null);
            contrato.VincularTenantContratista(_otroTec.Id);
            tce.ContratosAcceso.Add(contrato);
            await tce.SaveChangesAsync();
        }

        Guid trabajadorId;
        Guid documentoId;
        await using (var tec = Contexto(_otroTec.Id))
        {
            var propia = new Empresa("Otra Empresa contratista", "B10380202");
            tec.Empresas.Add(propia);
            tec.ProductosContratados.Add(LineaInboundVigente());
            var tipo = new TipoDocumento("Formación PRL", null, false, 1, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales);
            tec.TiposDocumento.Add(tipo);
            var trabajador = Trabajador.DeEmpresa(propia.Id, "Ana", "Pérez", "12345678Z");
            tec.Trabajadores.Add(trabajador);
            await tec.SaveChangesAsync();
            trabajadorId = trabajador.Id;
            var documento = Documento.DeTrabajador(trabajadorId, tipo.Id, _hoy, VigenciaDocumento.NoCaduca, "tec/formacion.pdf");
            tec.Documentos.Add(documento);
            documentoId = documento.Id;
            tec.PerfilesTrabajador.Add(PerfilTrabajador.Declarar(trabajadorId, "operario-mantenimiento",
                ["trabajos-en-altura"], ["riesgo-electrico"], "12345678901234", _hoy));
            await tec.SaveChangesAsync();
        }

        await using (var tec = Contexto(_otroTec.Id, _usuarioOtroTec))
        {
            var anterior = AutorizacionLecturaDocumental.Conceder(_tce.Id, contrato.Id, true, _hoy, null, _usuarioOtroTec, DateTime.UtcNow);
            var repositorio = new AutorizacionLecturaRepository(tec);
            repositorio.Agregar(anterior);
            repositorio.AgregarTrabajador(anterior.AsignarTrabajador(trabajadorId));
            await tec.SaveChangesAsync();
            (await repositorio.ExisteNoRevocadaAsync(_tce.Id, contrato.Id)).Should().BeTrue();
            (await repositorio.ObtenerTrabajadoresAsync(anterior.Id)).Should().ContainSingle().Which.TrabajadorId.Should().Be(trabajadorId);
            (await tec.AsignacionesTrabajadorContratoAcceso.AnyAsync()).Should().BeFalse();
        }

        await ComprobarSinAsignacionAsync(soloAutorizacionAnterior: true);
        await using (var tec = Contexto(_otroTec.Id, _usuarioOtroTec))
        {
            tec.ConsentimientosLecturaDocumental.Add(ConsentimientoLecturaDocumental.Otorgar(_usuarioOtroTec, "v1", DateTime.UtcNow, await tec.Empresas.Where(e => e.EsPropia && !e.EstaEliminado).Select(e => e.Id).SingleAsync()));
            tec.ConfirmacionesTenantTce.Add(ConfirmacionTenantTce.Confirmar(_tce.Id, _usuarioOtroTec, DateTime.UtcNow));
            await tec.SaveChangesAsync();
        }
        await ComprobarSinAsignacionAsync(soloAutorizacionAnterior: false);

        // Control positivo con el mismo contrato, Trabajador y autorización anterior.
        await using (var tec = Contexto(_otroTec.Id, _usuarioOtroTec))
        {
            tec.AsignacionesTrabajadorContratoAcceso.Add(AsignacionTrabajadorContratoAcceso.Asignar(
                _tce.Id, contrato.Id, contrato.CentroId, trabajadorId, _usuarioOtroTec, DateTime.UtcNow));
            await tec.SaveChangesAsync();
        }
        (await ConfirmacionAsignacionesDePrueba.ConfirmarPendientesAsync(_cadena, _otroTec.Id)).Should().Be(1);
        await using (var tec = Contexto(_otroTec.Id, _usuarioOtroTec))
            await new SenalizadorInboundEnBase(tec).SenalarPerfilTrabajadorCambiadoAsync(trabajadorId);

        await using (var tce = Contexto(_tce.Id, _usuarioTce))
        {
            var lector = new LectorDocumentosInboundEnBase(tce);
            (await lector.DocumentosAutorizadosAsync(contrato.Id)).Select(d => d.DocumentoId).Should().Contain(documentoId);
            (await lector.ArchivoAutorizadoAsync(contrato.Id, documentoId)).Should().NotBeNull();
            (await new LectorAsignacionesContratoTceEnBase(tce).AsignacionesDelContratoAsync(contrato.Id))
                .Should().ContainSingle().Which.TrabajadorId.Should().Be(trabajadorId);
            (await tce.SenalesInbound.AnyAsync(s => s.Tipo == TipoSenalInbound.PerfilTrabajadorCambiado && s.ObjetoId == trabajadorId
                && s.ContratoAccesoId == contrato.Id)).Should().BeTrue();
        }
        (await PerfilesLegiblesAsync()).Should().ContainSingle("con la asignación confirmada el perfil sí se lee: el control es sensible")
            .Which.Should().Be(trabajadorId);

        async Task<List<Guid>> PerfilesLegiblesAsync()
        {
            await using var tce = Contexto(_tce.Id, _usuarioTce, propietarioFirmado: true);
            return (await LecturaInboundBajoRuntimeTests.PerfilesFueraDeTransaccionAsync(tce, contrato.Id)).Select(p => p.TrabajadorId).ToList();
        }

        async Task ComprobarSinAsignacionAsync(bool soloAutorizacionAnterior)
        {
            await using (var tec = Contexto(_otroTec.Id, _usuarioOtroTec))
                await new SenalizadorInboundEnBase(tec).SenalarPerfilTrabajadorCambiadoAsync(trabajadorId);

            await using var tce = Contexto(_tce.Id, _usuarioTce);
            var lector = new LectorDocumentosInboundEnBase(tce);
            var amparo = await lector.AutorizacionDelContratoAsync(contrato.Id);
            if (soloAutorizacionAnterior)
                amparo.Should().BeNull();
            else
                amparo.Should().NotBeNull("el consentimiento y la confirmación ya amparan la lectura de Empresa");
            (await lector.DocumentosAutorizadosAsync(contrato.Id)).Should().BeEmpty();
            (await lector.ArchivoAutorizadoAsync(contrato.Id, documentoId)).Should().BeNull();
            (await new LectorAsignacionesContratoTceEnBase(tce).AsignacionesDelContratoAsync(contrato.Id)).Should().BeEmpty();
            (await tce.SenalesInbound.AnyAsync(s => s.Tipo == TipoSenalInbound.PerfilTrabajadorCambiado && s.ObjetoId == trabajadorId))
                .Should().BeFalse();
            (await PerfilesLegiblesAsync()).Should().BeEmpty(soloAutorizacionAnterior
                ? "la autorización anterior por contrato no da lectura del Perfil del Trabajador"
                : "sin asignación confirmada, ni la autorización anterior ni el consentimiento dan lectura del perfil");
        }
    }
}
