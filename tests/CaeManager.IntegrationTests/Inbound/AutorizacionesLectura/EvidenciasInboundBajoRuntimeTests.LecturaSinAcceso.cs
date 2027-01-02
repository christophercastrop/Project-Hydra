using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.ContratosAcceso;
using CaeManager.Application.Inbound.ContratosAcceso.EvidenciasInbound;
using CaeManager.Application.Inbound.ContratosAcceso.Queries.ObtenerColaValidacionInbound;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using CaeManager.Infrastructure.Identity;
using CaeManager.Infrastructure.Inbound.Autorizacion;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CaeManager.IntegrationTests.Inbound.AutorizacionesLectura;

public partial class EvidenciasInboundBajoRuntimeTests
{
    [Theory]
    [InlineData("alta futura")]
    [InlineData("baja pasada")]
    [InlineData("Empresa contratista de baja")]
    [InlineData("contrato finalizado con cierre futuro")]
    public async Task La_cola_permite_validar_y_registrar_en_firme_sin_habilitar_el_acceso(string caso)
    {
        await using var tce = AbrirContexto();
        var contratos = (IContratosAccesoQueryContext)tce;
        (await contratos.ListarAsignacionesConfirmadasAsync(_contratista.Id, _contrato.CentroId, _ana, default))
            .Should().ContainSingle();

        if (caso == "Empresa contratista de baja")
        {
            await using var datos = AbrirContexto();
            var empresa = await datos.Empresas.SingleAsync(e => e.Id == _contrato.EmpresaContratistaId);
            empresa.MarcarComoEliminado(_usuarioLector);
            await datos.SaveChangesAsync();
        }
        else if (caso == "contrato finalizado con cierre futuro")
        {
            await using var datos = AbrirContexto();
            var contrato = await datos.ContratosAcceso.Include(c => c.Participaciones).SingleAsync(c => c.Id == _contrato.Id);
            contrato.Finalizar(_hoy.AddDays(2), _hoy);
            await datos.SaveChangesAsync();
        }
        else
        {
            await FijarPeriodoLaboralAsync(caso == "alta futura" ? _hoy.AddDays(7) : null,
                caso == "baja pasada" ? _hoy.AddDays(-1) : null);
        }

        var cola = new ObtenerColaValidacionInboundQueryHandler(tce, Alcance(), Usuario(), new LectorDocumentosInboundEnBase(tce),
            tce, tce, tce, tce, tce, new AutorizacionInboundQuePermite(), tce);
        var filas = await cola.Handle(new(), default);
        var formacion = filas.Single(d => d.DocumentoOrigenId == _formacion);
        var certificado = filas.Single(d => d.DocumentoOrigenId == _aptitudMarcada);
        formacion.Identificador.Should().Be("12345678Z");
        certificado.Identificador.Should().Be("12345678Z");
        var validar = new RegistrarVeredictoInboundCommand(_contrato.Id, _formacion, _tipoFormacionX, Vistas(_formacion), HuellaOriginal)
        {
            IdentidadVista = new(formacion.Identificador),
            Visualizacion = new(_usuarioLector, _formacion, HuellaOriginal)
        };
        var registrar = new RegistrarEvidenciaInboundCommand(_contrato.Id, _aptitudMarcada, _tipoAptitudX,
            ConclusionAptitud.Apto, Vistas(_aptitudMarcada), HuellaVista: HuellaAptitud)
        {
            IdentidadVista = new(certificado.Identificador),
            Visualizacion = new(_usuarioLector, _aptitudMarcada, HuellaAptitud)
        };

        await using (var tec = Contexto(_contratista.Id, _usuarioContratista))
        {
            (await tec.Trabajadores.SingleAsync(t => t.Id == _ana)).CorregirDocumentoIdentidad("X1234567L");
            await tec.SaveChangesAsync();
        }
        (await RegistroPrevio(tce).Handle(validar, default)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await CrearRegistro(tce, tce).Handle(registrar, default)).Error.Codigo.Should().Be(ConcurrenciaOptimista.CodigoConflicto);
        (await tce.VeredictosInbound.AnyAsync()).Should().BeFalse();
        (await tce.EvidenciasInbound.AnyAsync()).Should().BeFalse();

        var recarga = await cola.Handle(new(), default);
        NumeroIdentidadVisto Actual(Guid documento)
        {
            var numero = recarga.Single(d => d.DocumentoOrigenId == documento).Identificador;
            numero.Should().Be("X1234567L");
            return new(numero);
        }

        (await RegistroPrevio(tce).Handle(validar with { IdentidadVista = Actual(_formacion) }, default)).EsExitoso.Should().BeTrue();
        (await CrearRegistro(tce, tce).Handle(registrar with { IdentidadVista = Actual(_aptitudMarcada) }, default)).EsExitoso.Should().BeTrue();

        await using var lectura = AbrirContexto();
        var veredicto = await lectura.VeredictosInbound.SingleAsync(v => v.DocumentoOrigenId == _formacion);
        veredicto.Tipo.Should().Be(TipoVeredictoInbound.Validado);
        veredicto.Estado.Should().Be(EstadoVeredictoInbound.EnVentana);
        var evidencia = await lectura.EvidenciasInbound.SingleAsync(e => e.DocumentoOrigenId == _aptitudMarcada);
        evidencia.Estado.Should().Be(EstadoEvidenciaInbound.Aceptada);
        evidencia.ConclusionAptitud.Should().Be(ConclusionAptitud.Apto);
        (await contratos.ListarAsignacionesConfirmadasAsync(_contratista.Id, _contrato.CentroId, _ana, default))
            .Should().BeEmpty();
        var filtro = new FiltroAsignacionesConfirmadas(_contratista.Id, _contrato.CentroId, _ana, [_contrato.Id]);
        (await contratos.ListarConfirmadasPorLoteAsync([filtro], default)).Should().BeEmpty();
        if (caso == "Empresa contratista de baja")
        {
            var cupo = await contratos.ListarConfirmadasPorLoteAsync([filtro], default, conEmpresaDeBaja: true);
            cupo.Should().ContainSingle().Which.TenantTecDelLote.Should().Be(_contratista.Id);
        }
    }

    [Fact]
    public async Task El_certificado_en_firme_no_permite_entrar_con_un_carne_vigente_antes_del_alta()
    {
        var (_, portero, carne) = await PrepararEntradaAutorizadaAsync();
        await PedirCertificadoAsync();
        await FijarPeriodoLaboralAsync(_hoy.AddDays(7), null);
        await RegistrarAsync(_aptitudMarcada, _tipoAptitudX, ConclusionAptitud.Apto);

        await using var porteria = Contexto(_lector.Id, portero, Roles.ControlAcceso);
        (await EntrarAsync(porteria, portero, carne)).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        await FijarPeriodoLaboralAsync(_hoy, null);
        (await EntrarAsync(porteria, portero, carne)).EsExitoso.Should().BeTrue();
    }

    private async Task FijarPeriodoLaboralAsync(DateOnly? alta, DateOnly? baja)
    {
        await using var tec = Contexto(_contratista.Id, _usuarioContratista);
        var ana = await tec.Trabajadores.SingleAsync(t => t.Id == _ana);
        ana.ActualizarFicha(null, null, null, null, null, alta, baja, null, null, null, null);
        await tec.SaveChangesAsync();
    }
}
