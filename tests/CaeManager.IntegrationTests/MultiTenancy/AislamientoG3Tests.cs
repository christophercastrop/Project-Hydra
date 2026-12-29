using CaeManager.Application.Asignaciones.Queries.ObtenerAsignaciones;
using CaeManager.Application.Asignaciones.Queries.ObtenerAsignacionesDocumentacionPorCentro;
using CaeManager.Application.Centros.Commands.AnadirAliasCentro;
using CaeManager.Application.Centros.Commands.QuitarAliasCentro;
using CaeManager.Application.Centros.Queries.ObtenerAliasDeCentro;
using CaeManager.Application.Centros.Queries.ObtenerCentroPorId;
using CaeManager.Application.Centros.Queries.ObtenerCentros;
using CaeManager.Application.Centros.Queries.ObtenerCentrosParaSelector;
using CaeManager.Application.Centros.Queries.ObtenerDocumentacionVehiculosDeCentro;
using CaeManager.Application.Centros.Queries.ObtenerEmpresasDeCentrosVisibles;
using CaeManager.Application.Centros.Queries.ObtenerVehiculosConActividadDeCentro;
using CaeManager.Application.Clientes.Queries.ObtenerCentrosDeCliente;
using CaeManager.Application.Clientes.Queries.ObtenerClientePorId;
using CaeManager.Application.Clientes.Queries.ObtenerClientes;
using CaeManager.Application.Clientes.Queries.ObtenerClientesParaSelector;
using CaeManager.Application.Common;
using CaeManager.Application.Documentos.Queries.ObtenerEntidadesAsociadasDeDocumentos;
using CaeManager.Application.Empresas.Queries.ObtenerCentrosConActividadDeEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerClientesDeEmpresa;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresaPorId;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresas;
using CaeManager.Application.Empresas.Queries.ObtenerEmpresasParaSelector;
using CaeManager.Application.Proyectos.Commands.CerrarProyecto;
using CaeManager.Application.Proyectos.Commands.ReabrirProyecto;
using CaeManager.Application.Proyectos.Queries.ObtenerProyectoPorId;
using CaeManager.Application.Proyectos.Queries.ObtenerProyectos;
using CaeManager.Application.Proyectos.Queries.ObtenerProyectosParaSelector;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTipoDocumentoPorId;
using CaeManager.Application.TiposDocumento.Queries.ObtenerTiposDocumento;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadorPorId;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadores;
using CaeManager.Application.Trabajadores.Queries.ObtenerTrabajadoresParaSelector;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculoPorId;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculos;
using CaeManager.Application.Vehiculos.Queries.ObtenerVehiculosParaSelector;
using CaeManager.Application.Visitas.Queries.ObtenerDocumentacionVisita;
using CaeManager.Application.Visitas.Queries.ObtenerVisitaPorId;
using CaeManager.Application.Visitas.Queries.ObtenerVisitas;
using CaeManager.Domain.Centros;
using CaeManager.Domain.Common;
using CaeManager.Domain.Documentos;
using CaeManager.Infrastructure.Persistence;
using CaeManager.Infrastructure.Persistence.Seed;
using CaeManager.IntegrationTests.Arranque;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace CaeManager.IntegrationTests.MultiTenancy;

[Collection(ColeccionPilotoOutbound.Nombre)]
public class AislamientoG3Tests(EscalaYAislamientoFixture datos, ITestOutputHelper salida)
    : IClassFixture<EscalaYAislamientoFixture>
{
    // El piloto D tiene obras abiertas, Trabajadores, Vehículos, Visitas y dos Clientes empresariales.
    private const string Nombre = CatalogoPilotoOutbound.NombreTenantD;

    [Fact]
    public async Task Cada_peticion_tiene_control_en_ambos_sentidos_o_una_excepcion_motivada()
    {
        datos.Piloto.Tenants[Nombre].Should().NotBe(datos.Otro.Tenants[Nombre]);
        var ida = await new Escenario(datos, datos.Piloto, datos.Otro).EjecutarAsync();
        var vuelta = await new Escenario(datos, datos.Otro, datos.Piloto).EjecutarAsync();
        ida.Should().NotBeEmpty().And.BeEquivalentTo(vuelta);
        ida.UnionWith(await AislamientoG2Tests.ComprobarDatosI2Async());
        ida.UnionWith(await AislamientoInboundI2.EjecutarAsync(salida));
        var i3 = await MatrizI3.ComprobarAsync(datos);
        ida.Should().NotIntersectWith(i3);
        ida.UnionWith(i3);
        salida.WriteLine($"{ida.Count} peticiones comprobadas en ambos sentidos.");
        CoberturaG3.Verificar(ida);
    }

    private sealed class Escenario(EscalaYAislamientoFixture fixture, LadoOperadorCae propio, LadoOperadorCae otro)
    {
        private readonly HashSet<Type> _verificadas = [];
        private readonly HashSet<Guid> _filas = [];

        public async Task<HashSet<Type>> EjecutarAsync()
        {
            await EnSesionAsync(propio, async (db, _) =>
            {
                var tenant = propio.Tenants[Nombre];
                async Task AnotarAsync<T>(IQueryable<T> tabla) where T : EntidadConTenant =>
                    _filas.UnionWith(await tabla.Where(x => x.TenantId == tenant).Select(x => x.Id).ToListAsync());

                await AnotarAsync(db.Centros);
                await AnotarAsync(db.Empresas);
                await AnotarAsync(db.Trabajadores);
                await AnotarAsync(db.Vehiculos);
                await AnotarAsync(db.Asignaciones);
                await AnotarAsync(db.Proyectos);
                await AnotarAsync(db.TiposDocumento);
                await AnotarAsync(db.Visitas);
                return true;
            });
            _filas.Should().NotBeEmpty().And.NotIntersectWith(otro.Ids);

            var ficha = fixture.FichaDe(propio, Nombre);
            var centro = ficha.Centro!.Value;
            var empresa = ficha.Empresa!.Value;
            var clienteEmpresarial = ficha.Cliente!.Value;
            var trabajador = ficha.Trabajador!.Value;

            await ListaAsync(new ObtenerCentrosParaSelectorQuery(), x => x.Id, centro);
            await ListaAsync(new ObtenerEmpresasParaSelectorQuery(), x => x.Id, empresa);
            await ListaAsync(new ObtenerClientesParaSelectorQuery(), x => x.Id, clienteEmpresarial);
            await ListaAsync(new ObtenerEmpresasDeCentrosVisiblesQuery(), x => x.Id, empresa);
            await ListaAsync(new ObtenerTrabajadoresParaSelectorQuery(AlcanceSelectorTrabajadores.Cartera), x => x.Id, trabajador);
            var vehiculos = await ListaAsync(new ObtenerVehiculosParaSelectorQuery(), x => x.Id);
            var proyectos = await ListaAsync(new ObtenerProyectosParaSelectorQuery(), x => x.Id);
            var tipos = await ListaAsync(new ObtenerTiposDocumentoQuery(), x => x.Id);

            await ListaPorIdAsync(new ObtenerCentrosDeClienteQuery(clienteEmpresarial), x => x.Id);
            await ListaPorIdAsync(new ObtenerCentrosConActividadDeEmpresaQuery(empresa), x => x.Id);
            await ListaPorIdAsync(new ObtenerClientesDeEmpresaQuery(empresa), x => x.Id);
            await ListaPorIdAsync(new ObtenerAsignacionesDocumentacionPorCentroQuery(centro), x => x.AsignacionId);
            await ListaPorIdAsync(new ObtenerVehiculosConActividadDeCentroQuery(centro), x => x.Id);
            await ListaPorIdAsync(new ObtenerDocumentacionVehiculosDeCentroQuery(centro), x => x.VehiculoId);

            await PaginaAsync(new ObtenerAsignacionesQuery(null, TamanoPagina: 100), x => x.Id);
            await PaginaAsync(new ObtenerCentrosQuery(null, null, TamanoPagina: 100), x => x.Id);
            await PaginaAsync(new ObtenerClientesQuery(null, null, TamanoPagina: 100), x => x.Id);
            await PaginaAsync(new ObtenerEmpresasQuery(null, TamanoPagina: 100), x => x.Id);
            await PaginaAsync(new ObtenerProyectosQuery(TamanoPagina: 100), x => x.Id);
            await PaginaAsync(new ObtenerTrabajadoresQuery(null, TamanoPagina: 100), x => x.Id);
            await PaginaAsync(new ObtenerVehiculosQuery(null, TamanoPagina: 100), x => x.Id);
            await PaginaAsync(new ObtenerEntidadesAsociadasDeDocumentosQuery(null, AmbitoAplicacion.Trabajador, TamanoPagina: 100),
                x => x.Id);
            var visitas = await PaginaAsync(new ObtenerVisitasQuery(null, false, null, TamanoPagina: 100), x => x.Id);

            await FichaAsync(new ObtenerCentroPorIdQuery(centro), x => x.Id, centro);
            await FichaAsync(new ObtenerEmpresaPorIdQuery(empresa), x => x.Id, empresa);
            await FichaAsync(new ObtenerClientePorIdQuery(clienteEmpresarial), x => x.Id, clienteEmpresarial);
            await FichaAsync(new ObtenerTrabajadorPorIdQuery(trabajador), x => x.Id, trabajador);
            var vehiculo = vehiculos.First().Id;
            await FichaAsync(new ObtenerVehiculoPorIdQuery(vehiculo), x => x.Id, vehiculo);
            var tipo = tipos.First().Id;
            await FichaAsync(new ObtenerTipoDocumentoPorIdQuery(tipo), x => x.Id, tipo);
            var visita = visitas.First().Id;
            await FichaAsync(new ObtenerVisitaPorIdQuery(visita), x => x.Id, visita);
            await FichaAsync(new ObtenerDocumentacionVisitaQuery(visita), x => x.EmpresaId, empresa);
            var proyecto = proyectos.First(x => x.EstaAbierto).Id;
            await FichaAsync(new ObtenerProyectoPorIdQuery(proyecto), x => x.Id, proyecto);

            await NombresDeCentroAsync(centro);
            await CicloDeObraAsync(proyecto);
            return _verificadas;
        }

        private async Task<T> EnSesionAsync<T>(LadoOperadorCae lado, Func<CaeManagerDbContext, ISender, Task<T>> ejecutar) =>
            await fixture.ComoGestorEnAsync(lado, Nombre, async sp =>
            {
                var db = sp.GetRequiredService<CaeManagerDbContext>();
                await db.Database.OpenConnectionAsync();
                try
                {
                    var rolCorrecto = await db.Database.SqlQueryRaw<bool>("""
                        SELECT current_user = 'cae_app_runtime' AND NOT rolsuper AND NOT rolbypassrls
                            AND row_security_active('public."Centros"'::regclass)
                            AND row_security_active('public."CentrosAlias"'::regclass)
                            AND row_security_active('public."Proyectos"'::regclass)
                            AND row_security_active('public."Empresas"'::regclass)
                            AND row_security_active('public."Trabajadores"'::regclass)
                            AND row_security_active('public."Asignaciones"'::regclass)
                            AND row_security_active('public."Vehiculos"'::regclass)
                            AND row_security_active('public."Visitas"'::regclass)
                            AND row_security_active('public."TiposDocumento"'::regclass) AS "Value"
                        FROM pg_roles WHERE rolname = current_user
                        """).SingleAsync();
                    rolCorrecto.Should().BeTrue("cada envío debe usar el rol de la aplicación con RLS activa");
                    return await ejecutar(db, sp.GetRequiredService<ISender>());
                }
                finally
                {
                    await db.Database.CloseConnectionAsync();
                }
            });

        private Task<T> EnviarAsync<T>(LadoOperadorCae lado, IRequest<T> peticion) =>
            EnSesionAsync(lado, (_, sender) => sender.Send(peticion));

        private void SinIdsDelOtro(object peticion, object resultado) =>
            LecturasDePantalla.Guids(LecturasDePantalla.Json(resultado)).Should()
                .NotIntersectWith(otro.Ids, "{0} solo debe incluir datos autorizados", peticion.GetType().Name);

        private void ComprobarFilas<T>(object peticion, IReadOnlyList<T> filas, Func<T, Guid> id)
        {
            filas.Should().NotBeEmpty("control positivo de {0}", peticion.GetType().Name);
            filas.Select(id).Should().OnlyContain(x => _filas.Contains(x),
                "las filas de {0} deben proceder del Tenant propietario", peticion.GetType().Name);
            SinIdsDelOtro(peticion, filas);
        }

        private async Task<IReadOnlyList<T>> ListaAsync<T>(
            IRequest<IReadOnlyList<T>> consulta, Func<T, Guid> id, Guid? esperado = null)
        {
            var filas = await EnviarAsync(propio, consulta);
            ComprobarFilas(consulta, filas, id);
            if (esperado.HasValue)
                filas.Select(id).Should().Contain(esperado.Value, "control de {0}", consulta.GetType().Name);
            _verificadas.Add(consulta.GetType());
            return filas;
        }

        private async Task<IReadOnlyList<T>> PaginaAsync<T>(IRequest<ResultadoPaginado<T>> consulta, Func<T, Guid> id)
        {
            var pagina = await EnviarAsync(propio, consulta);
            ComprobarFilas(consulta, pagina.Elementos, id);
            pagina.TotalElementos.Should().Be(pagina.Elementos.Count, "el piloto D cabe entero en una página de {0}",
                consulta.GetType().Name);
            _verificadas.Add(consulta.GetType());
            return pagina.Elementos;
        }

        private async Task ListaPorIdAsync<T>(IRequest<IReadOnlyList<T>> consulta, Func<T, Guid> id)
        {
            (await EnviarAsync(otro, consulta)).Should().BeEmpty("la clave de {0} pertenece al otro Tenant propietario",
                consulta.GetType().Name);
            await ListaAsync(consulta, id);
        }

        private async Task FichaAsync<T>(IRequest<T?> consulta, Func<T, Guid> id, Guid esperado) where T : class
        {
            var fila = await EnviarAsync(propio, consulta);
            fila.Should().NotBeNull("control positivo de {0}", consulta.GetType().Name);
            id(fila!).Should().Be(esperado);
            _filas.Should().Contain(esperado);
            SinIdsDelOtro(consulta, fila!);
            (await EnviarAsync(otro, consulta)).Should().BeNull("el identificador de {0} es ajeno", consulta.GetType().Name);
            _verificadas.Add(consulta.GetType());
        }

        private async Task CambiarAsync(IRequest<Result> orden, string codigo, Func<Task<bool>> leer, bool antes, bool despues)
        {
            var nombre = orden.GetType().Name;
            (await leer()).Should().Be(antes, "precondición de {0}", nombre);
            var rechazo = await EnviarAsync(otro, orden);
            rechazo.EsFallido.Should().BeTrue("rechazo de {0}", nombre);
            rechazo.Error.Codigo.Should().Be(codigo);
            (await leer()).Should().Be(antes, "el rechazo de {0} debe conservar el estado", nombre);
            var aceptada = await EnviarAsync(propio, orden);
            aceptada.EsExitoso.Should().BeTrue("control positivo de {0}, código {1}", nombre, aceptada.Error.Codigo);
            (await leer()).Should().Be(despues, "efecto persistido de {0}", nombre);
            _verificadas.Add(orden.GetType());
        }

        private async Task NombresDeCentroAsync(Guid centro)
        {
            var texto = $"Nave {Guid.NewGuid():N}";
            var consulta = new ObtenerAliasDeCentroQuery(centro);
            Task<bool> ExisteAsync() => EnSesionAsync(propio, (db, _) =>
                db.CentrosAlias.AnyAsync(x => x.CentroId == centro && x.Texto == texto));

            await CambiarAsync(new AnadirAliasCentroCommand(centro, texto, ClaseAliasCentro.OtroNombre, OrigenAliasCentro.Correo),
                "Centro.NoEncontrado", ExisteAsync, false, true);
            var nombres = await EnviarAsync(propio, consulta);
            var alias = nombres.Single(x => x.Texto == texto);
            alias.Id.Should().NotBeEmpty();
            SinIdsDelOtro(consulta, nombres);
            (await EnviarAsync(otro, consulta)).Should().BeEmpty();
            _verificadas.Add(consulta.GetType());
            await CambiarAsync(new QuitarAliasCentroCommand(centro, alias.Id), "Centro.NoEncontrado", ExisteAsync, true, false);
        }

        private async Task CicloDeObraAsync(Guid proyecto)
        {
            var consulta = new ObtenerProyectoPorIdQuery(proyecto);
            async Task<ProyectoDetalleDto> LeerAsync() =>
                await EnviarAsync(propio, consulta) ?? throw new InvalidOperationException("Falta la obra propia.");
            async Task<bool> AbiertaAsync() => (await LeerAsync()).EstaAbierto;

            await CambiarAsync(new CerrarProyectoCommand(proyecto, DiaDeNegocio.Hoy(), (await LeerAsync()).Version),
                "Proyecto.NoEncontrado", AbiertaAsync, true, false);
            await CambiarAsync(new ReabrirProyectoCommand(proyecto, (await LeerAsync()).Version),
                "Proyecto.NoEncontrado", AbiertaAsync, false, true);
        }
    }
}
