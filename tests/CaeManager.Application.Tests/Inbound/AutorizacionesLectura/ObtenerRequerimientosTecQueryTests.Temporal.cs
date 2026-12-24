using System.Diagnostics;
using CaeManager.Application.Configuracion;
using CaeManager.Application.Inbound.AutorizacionesLectura;
using CaeManager.Application.Inbound.AutorizacionesLectura.Queries.ObtenerRequerimientosTec;
using CaeManager.Application.Tests.Plantillas;
using CaeManager.Domain.Configuracion;
using CaeManager.Domain.Documentos;
using CaeManager.Domain.Trabajadores;
using FluentAssertions;
using MediatR;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AutorizacionesLectura;

public partial class ObtenerRequerimientosTecQueryTests
{
    private sealed class Cronometrada(IConfiguracionQueryContext real, Action alLeer) : IConfiguracionQueryContext
    {
        public IQueryable<ParametroSistema> ParametrosSistema { get { alLeer(); return real.ParametrosSistema; } }
        public IQueryable<PreferenciaDashboardUsuario> PreferenciasDashboardUsuario => real.PreferenciasDashboardUsuario;
        public IQueryable<FiltroGuardado> FiltrosGuardados => real.FiltrosGuardados;
        public IQueryable<OrdenCajasFicha> OrdenesCajasFicha => real.OrdenesCajasFicha;
        public IQueryable<EstadoAutomatizacion> EstadosAutomatizacion => real.EstadosAutomatizacion;
    }

    private IRequestHandler<ObtenerRequerimientosTecQuery, IReadOnlyList<RequerimientoTecDto>> Crear(bool anterior, IConfiguracionQueryContext conf)
    {
        var lector = new LectorRequerimientosTecFalso(_requisitos, _tenantTce);
        var usuario = new CurrentUserServiceFalso(Guid.NewGuid(), Administrador);
        return anterior
            ? new HandlerRequerimientosTecAnterior(lector, _asignaciones, _trabajadores, _empresas, _tipos, _documentos, conf, usuario, new AutorizacionInboundQuePermite(), _veredictos)
            : new ObtenerRequerimientosTecQueryHandler(lector, _asignaciones, _trabajadores, _empresas, _tipos, _documentos, conf, usuario, new AutorizacionInboundQuePermite(), _veredictos);
    }

    [Fact]
    public async Task TEMPORAL_mismo_resultado_que_el_handler_anterior()
    {
        var filas = 0;
        for (var semilla = 0; semilla < 40; semilla++)
        {
            var caso = new ObtenerRequerimientosTecQueryTests();
            caso.SembrarVariado(new Random(semilla), 12);
            foreach (var conVeredictos in new[] { true, false })
            {
                var antes = await caso.Crear(true, caso._configuracion).Handle(new(conVeredictos), default);
                var ahora = await caso.Crear(false, caso._configuracion).Handle(new(conVeredictos), default);
                Volcar(ahora).Should().Be(Volcar(antes), $"semilla {semilla}");
                filas += antes.Count;
            }
        }
        File.AppendAllText(Path.Combine(Path.GetTempPath(), "ren01-medicion.txt"), $"equivalencia: 40 semillas, {filas} filas comparadas\n");
    }

    [Fact]
    public async Task TEMPORAL_medicion()
    {
        foreach (var n in new[] { 50, 100, 500, 1000 })
        {
            var caso = new ObtenerRequerimientosTecQueryTests();
            var tipos = Enumerable.Range(0, 6).Select(i => new TipoDocumento($"Tipo {i}", null, false, 10 + i, AmbitoAplicacion.Trabajador,
                sensibilidad: SensibilidadDocumental.DatosPersonales)).ToList();
            caso._tipos.ListaTiposDocumento.AddRange(tipos);
            var plantilla = Enumerable.Range(0, n).Select(i => Trabajador.DeEmpresa(caso._propia.Id, $"N{i}", $"A{i}", $"PAS{i:00000}")).ToList();
            caso._trabajadores.ListaTrabajadores.AddRange(plantilla);
            caso.Asignar(trabajadores: [.. plantilla]);
            foreach (var tipo in tipos)
            {
                var requisito = caso.Requisito(tipo.Nombre);
                caso._requisitos.Add(requisito);
                foreach (var t in plantilla)
                    caso.Veredicto(requisito, caso.DocumentoDe(t, tipo, VigenciaDocumento.VenceEl(caso._hoy.AddMonths(6))), EstadoVeredictoTec.Aceptada, Validada);
            }
            foreach (var conVeredictos in new[] { false, true })
                foreach (var anterior in new[] { true, false })
                {
                    double pared = double.MaxValue, cpu = double.MaxValue;
                    var filas = 0;
                    for (var vuelta = 0; vuelta < 3; vuelta++)
                    {
                        var reloj = new Stopwatch();
                        var inicioCpu = TimeSpan.Zero;
                        var handler = caso.Crear(anterior, new Cronometrada(caso._configuracion, () =>
                        {
                            inicioCpu = Process.GetCurrentProcess().TotalProcessorTime;
                            reloj.Start();
                        }));
                        filas = (await handler.Handle(new(conVeredictos), default)).Count;
                        pared = Math.Min(pared, reloj.Elapsed.TotalMilliseconds);
                        cpu = Math.Min(cpu, (Process.GetCurrentProcess().TotalProcessorTime - inicioCpu).TotalMilliseconds);
                    }
                    File.AppendAllText(Path.Combine(Path.GetTempPath(), "ren01-medicion.txt"),
                        $"trabajadores={n} documentos={n * 6} filas={filas} conVeredictos={conVeredictos} {(anterior ? "ANTES" : "DESPUES")} pared={pared:F1} ms cpu={cpu:F0} ms\n");
                }
        }
    }
}
