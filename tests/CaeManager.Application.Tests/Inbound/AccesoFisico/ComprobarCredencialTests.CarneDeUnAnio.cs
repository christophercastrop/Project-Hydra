using CaeManager.Application.Inbound.AccesoFisico.Comprobar;
using CaeManager.Application.Inbound.AccesoFisico.Registrar;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Domain.Inbound.AccesoFisico;
using CaeManager.Domain.Inbound.ContratosAcceso;
using CaeManager.Domain.Inbound.EvidenciasInbound;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

/// <summary>
/// El código del carné vale hasta el fin del contrato, con un máximo de un año (DECISION_LOG 2026-12-24, punto 1), y lo que
/// retira el acceso corta en la lectura siguiente. Cada caso usa el mismo código, firmado con la fecha más larga posible: entra,
/// ocurre el cambio y, sin descargar nada de nuevo, ni la comprobación lo da por autorizado ni se registra otra entrada.
/// </summary>
public partial class ComprobarCredencialTests
{
    // Propiedad y no campo: Hoy es un campo estático de otro fichero de esta clase parcial y el orden de inicio no está garantizado.
    private static DateOnly UltimoDiaDelAnio => Hoy.AddYears(1).AddDays(-1);

    [Theory]
    [InlineData("credencial revocada", ResultadoComprobacionCredencial.CredencialNoValida)]
    [InlineData("credencial regenerada", ResultadoComprobacionCredencial.CredencialNoValida)]
    [InlineData("credencial caducada", ResultadoComprobacionCredencial.CredencialNoValida)]
    [InlineData("claves retiradas de emergencia", ResultadoComprobacionCredencial.CredencialNoValida)]
    [InlineData("contrato finalizado hoy", ResultadoComprobacionCredencial.NoAutorizado)]
    [InlineData("contrato finalizado ayer", ResultadoComprobacionCredencial.NoAutorizado)]
    [InlineData("contrato acortado a ayer", ResultadoComprobacionCredencial.NoAutorizado)]
    [InlineData("contrato suspendido", ResultadoComprobacionCredencial.NoAutorizado)]
    [InlineData("participación retirada", ResultadoComprobacionCredencial.NoAutorizado)]
    [InlineData("asignación individual retirada", ResultadoComprobacionCredencial.NoAutorizado)]
    [InlineData("DNI o NIE corregido", ResultadoComprobacionCredencial.NoAutorizado)]
    [InlineData("documento que deja de valer", ResultadoComprobacionCredencial.NoAutorizado)]
    public async Task Un_codigo_firmado_a_un_ano_deja_de_dar_entrada_en_la_lectura_siguiente_al_cambio(
        string cambio, ResultadoComprobacionCredencial esperado)
    {
        EnRegla();
        var token = Token(fechaMaxima: UltimoDiaDelAnio);
        (await ComprobarOk(token)).Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado, "control: antes del cambio vale");
        (await Entrar(token)).EsExitoso.Should().BeTrue("control: antes del cambio entra");
        (await Salir(token)).EsExitoso.Should().BeTrue();

        switch (cambio)
        {
            case "credencial revocada":
                _credencial.Revocar(MotivoRevocacionCredencial.PerdidaOExtravio, _portero, Ahora.UtcDateTime);
                break;
            case "credencial regenerada":
                _credencial.Regenerar(_credencial.SujetoNombre, "12345678Z", _portero, Ahora.UtcDateTime);
                break;
            case "credencial caducada": _credencial.Caducar(Ahora.UtcDateTime); break;
            case "claves retiradas de emergencia": _firmante.RetirarTodo(); break;
            case "contrato finalizado hoy": _contrato.Finalizar(Hoy, Hoy); break;
            case "contrato finalizado ayer": _contrato.Finalizar(Ayer, Hoy); break;
            case "contrato acortado a ayer":
                _contrato.Actualizar(Ayer, CambioNotasContrato.Conservar, _portero, Ahora.UtcDateTime);
                break;
            case "contrato suspendido": _contrato.Suspender(); break;
            case "participación retirada":
                _contrato.AnadirParticipacion(Guid.NewGuid(), new DateOnly(2026, 6, 1));
                _contrato.RetirarParticipacion(_contrato.EmpresaContratistaId, Hoy, _portero, Ahora.UtcDateTime);
                break;
            case "asignación individual retirada":
                foreach (var asignacion in _contratos.AsignacionesIndividuales)
                    asignacion.Retirar(_portero, Ahora.UtcDateTime);
                break;
            case "DNI o NIE corregido": _contratos.DocumentosActuales[(_tenantContratista, _trabajador)] = "87654321X"; break;
            case "documento que deja de valer":
                foreach (var evidencia in _evidencias)
                    evidencia.Rechazar(CausaRechazoEvidenciaInbound.Ilegible, "No se lee", _portero, Ahora.UtcDateTime);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(cambio), cambio, null);
        }

        (await ComprobarOk(token)).Resultado.Should().Be(esperado);
        (await Entrar(token)).Error.Should().Be(esperado == ResultadoComprobacionCredencial.CredencialNoValida
            ? RegistroAccesoErrores.CredencialNoValida
            : RegistroAccesoErrores.EntradaNoAutorizada);
        _registros.Filas.Select(f => f.Tipo).Should().Equal(TipoRegistroAcceso.Entrada, TipoRegistroAcceso.Salida);
    }

    [Fact]
    public async Task Un_codigo_firmado_a_un_ano_no_entra_en_un_Centro_dado_de_baja()
    {
        EnRegla();
        var token = Token(fechaMaxima: UltimoDiaDelAnio);
        (await ComprobarOk(token)).Resultado.Should().Be(ResultadoComprobacionCredencial.Autorizado, "control: antes de la baja vale");

        _asignaciones.CentroEliminado = _centro;

        (await Comprobar(token)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await Entrar(token)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        _registros.Filas.Should().BeEmpty();
    }

    [Fact]
    public async Task Un_codigo_firmado_a_un_ano_no_entra_al_dia_siguiente_del_fin_de_un_contrato_que_se_acorto()
    {
        EnRegla();
        var token = Token(fechaMaxima: UltimoDiaDelAnio);
        _contrato.Actualizar(Hoy, CambioNotasContrato.Conservar, _portero, Ahora.UtcDateTime);

        (await Entrar(token)).EsExitoso.Should().BeTrue("el último día del contrato todavía se entra");
        (await Salir(token)).EsExitoso.Should().BeTrue();
        (await Entrar(token, horaDelServidor: Ahora.AddDays(1))).Error.Should().Be(RegistroAccesoErrores.EntradaNoAutorizada);
        _registros.Filas.Should().HaveCount(2);
    }
}
