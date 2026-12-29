using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Bitacora;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Integraciones;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.AccesoFisico;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>Salida sin carné desde la lista de presentes: cierra la estancia elegida y ninguna otra.</summary>
public partial class ComprobarCredencialTests
{
    private sealed class BitacoraDeLosRegistros(List<RegistroAcceso> filas) : IBitacoraAccesoQueryContext
    {
        public IQueryable<RegistroAcceso> RegistrosAcceso => new TestAsyncQueryable<RegistroAcceso>(filas.AsQueryable());
        public IQueryable<Guid> EntradasConCredencialEmitida(Guid centroId) => throw new NotSupportedException();
        public IQueryable<DocumentoDeCredencial> DocumentosDeCredencial(IReadOnlyCollection<Guid> credencialIds) => throw new NotSupportedException();
    }

    private Task<Result<RegistroAccesoDto>> SalirSinCarne(Guid entradaId, DateTimeOffset? horaDelServidor = null) =>
        new RegistrarSalidaManualCommandHandler(
                new BitacoraDeLosRegistros(_registros.Filas), _asignaciones, new AlcanceDatosServiceFalso(tieneAccesoTotal: false),
                new UsuarioActual(_portero), ConPuerta(CapacidadInbound.ControlarAcceso), _registros, _registros,
                new InvalidadorAlcanceInerte(), new RelojQueAnota(horaDelServidor ?? Ahora, _registros.Traza))
            .Handle(new RegistrarSalidaManualCommand(_centro, entradaId), CancellationToken.None);

    [Fact]
    public async Task La_salida_sin_carne_tras_reentrar_no_cierra_la_estancia_nueva_con_la_entrada_anterior()
    {
        EnRegla();
        var token = Token();
        var primera = (await Entrar(token)).Valor;
        var primeraId = _registros.Filas.Single().Id;
        (await Salir(token)).EsExitoso.Should().BeTrue();
        (await Entrar(token)).EsExitoso.Should().BeTrue();
        var segundaId = _registros.Filas.Single(f => f.Tipo == TipoRegistroAcceso.Entrada && f.Id != primeraId).Id;

        var conLaAnterior = await SalirSinCarne(primeraId);
        conLaAnterior.Error.Should().Be(RegistroAccesoErrores.SinEntradaAbierta);
        _registros.Filas.Should().HaveCount(3, "la entrada anterior ya estaba cerrada");

        var conLaVigente = await SalirSinCarne(segundaId);
        conLaVigente.EsExitoso.Should().BeTrue();
        _registros.Filas.Should().HaveCount(4);
        (_registros.Filas.Last().Tipo, _registros.Filas.Last().Medio).Should().Be((TipoRegistroAcceso.Salida, MedioRegistroAcceso.Manual));
        primera.OcurridoEnUtc.Should().BeOnOrBefore(conLaVigente.Valor.OcurridoEnUtc);
    }

    [Fact]
    public async Task La_salida_sin_carne_con_el_reloj_atrasado_toma_la_hora_de_su_entrada_y_queda_marcada()
    {
        EnRegla();
        var entrada = (await Entrar(Token())).Valor;

        var salida = (await SalirSinCarne(_registros.Filas.Single().Id, Ahora.AddMinutes(-5))).Valor;

        (salida.HoraCorregida, salida.OcurridoEnUtc).Should().Be((true, entrada.OcurridoEnUtc));
        _registros.Filas.Last().RegistradoEnUtc.Should().Be(Ahora.AddMinutes(-5).UtcDateTime, "la hora del servidor se conserva");
    }
}
