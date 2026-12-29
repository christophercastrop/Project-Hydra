using System.Text;
using CaeManager.Application.Common;
using CaeManager.Application.Inbound.AccesoFisico.Presentes;
using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Application.Tests.Comunicaciones;
using CaeManager.Domain.Inbound.AccesoFisico;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.AccesoFisico;

public partial class ObtenerPresentesAhoraQueryTests
{
    private sealed record TenantFijo(Guid? TenantId) : ITenantActual;
    private sealed class RelojLista : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(A(13));
    }

    private readonly RegistroExportacionFalso _salidas = new();
    private readonly TenantFijo _tenant = new(Guid.NewGuid());

    private async Task<ListaEvacuacionDto?> CopiaPorteria(Guid centro, ActorAuditoria? actor = null,
        RegistroExportacionFalso? registro = null)
    {
        var mediador = new MediatorFalso { Respuesta = await Porteria(_portero).Handle(new(centro), default) };
        var handler = new ObtenerListaEvacuacionEnPorteriaQueryHandler(new Puerta(CapacidadInbound.ControlarAcceso),
            mediador, _contratos, new InvalidadorAlcanceInerte(), new UsuarioActual(_portero),
            new ActorAuditoriaFijoFalso(actor ?? ActorAuditoria.Normal(_portero)), _tenant, registro ?? _salidas, new RelojLista(), new NombresParaEvacuacion(_empresas));
        var copia = await handler.Handle(new(centro), default);
        if (copia is not null)
            mediador.Enviados.Should().HaveCount(2).And.OnlyContain(q => q.Equals(new ObtenerPresentesAhoraEnPorteriaQuery(centro)));
        return copia;
    }

    [Fact]
    public async Task Evacuacion_solo_incluye_entradas_abiertas_y_registra_la_exportacion_sin_nombres()
    {
        var salida = Entrada(_contratoA, _luis, A(7), "Luis Gil");
        Salida(salida, A(8));
        Entrada(_contratoA, _ana, A(9));
        Entrada(_contratoA, _ana, A(11));
        Entrada(_contratoAOtra, Guid.NewGuid(), A(12), "João Díaz");
        Entrada(_contratoB, _luis, A(10), "Fuera del Centro");

        var copia = (await CopiaPorteria(_centroA.Id))!;
        var texto = Encoding.UTF8.GetString(copia.Contenido);

        copia.Total.Should().Be(2);
        copia.ConsultaUtc.Should().Be(A(13));
        copia.NombreArchivo.Should().Be("evacuacion-20261109-120000Z.txt");
        texto.Should().Contain("Nave logística norte").And.Contain("09/11/2026 13:00:00 +01:00")
            .And.Contain("11:00:00 +01:00").And.Contain("Montajes Moncayo S.L.").And.Contain("João Díaz")
            .And.Contain("Fin de lista · 2 personas").And.NotContain("Luis Gil").And.NotContain("Fuera del Centro")
            .And.NotContain(_ana.ToString()).And.NotContain(_portero.ToString()).And.NotContain(_montajes.Id.ToString());
        texto.Split("Ana Pérez").Should().HaveCount(2);
        texto.Should().Contain("Total de personas · 2")
            .And.Contain("Solo incluye a quien tiene una entrada registrada. Puede haber más personas en el Centro.")
            .And.NotContain("No consta ninguna entrada abierta");
        var traza = _salidas.Filas.Should().ContainSingle().Which;
        traza.EntidadTipo.Should().Be(nameof(RegistroAcceso));
        traza.Filas.Should().Be(2);
        traza.Criterios.Keys.Should().BeEquivalentTo("centroId", "finalidad", "origen", "consultaUtc", "formato");
        traza.Criterios["centroId"].Should().Be(_centroA.Id.ToString());
        traza.Criterios["origen"].Should().Be("porteria");
    }

    [Fact]
    public async Task Evacuacion_distingue_un_Centro_vacio_del_no_asignado()
    {
        (await CopiaPorteria(_centroB.Id)).Should().BeNull();
        _salidas.Filas.Should().BeEmpty();
        var copia = (await CopiaPorteria(_centroA.Id))!;
        copia.Total.Should().Be(0);
        Encoding.UTF8.GetString(copia.Contenido).Should()
            .Contain("No consta ninguna entrada abierta. Puede haber personas en el Centro y el sistema no lo sabe.")
            .And.Contain("Solo incluye a quien tiene una entrada registrada.")
            .And.NotContain("Total de personas").And.NotContain("0 personas");
        _salidas.Filas.Should().ContainSingle().Which.Filas.Should().Be(0);
    }

    [Theory]
    [InlineData("entra alguien")]
    [InlineData("sale quien estaba")]
    public async Task Evacuacion_entrega_la_lista_de_su_instante_si_hay_movimientos_mientras_se_genera(string movimiento)
    {
        Entrada(_contratoA, _ana, A(8));
        var mediador = new MediatorFalso { Respuesta = await Porteria(_portero).Handle(new(_centroA.Id), default) };
        var antes = (PresentesAhoraDto)mediador.Respuesta!;
        var persona = antes.Presentes.Single();
        PresenteAhoraDto[] despues = movimiento == "entra alguien"
            ? [persona, persona with { Trabajador = "Luis Gil", EntradaParaSalidaManualId = Guid.NewGuid() }]
            : [];
        var traza = new RegistroExportacionFalso
        {
            AlRegistrar = () => mediador.Respuesta = antes with { Total = despues.Length, Presentes = despues }
        };
        var handler = new ObtenerListaEvacuacionEnPorteriaQueryHandler(new Puerta(CapacidadInbound.ControlarAcceso),
            mediador, _contratos, new InvalidadorAlcanceInerte(), new UsuarioActual(_portero),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_portero)), _tenant, traza, new RelojLista(), new NombresParaEvacuacion(_empresas));

        var copia = (await handler.Handle(new(_centroA.Id), default))!;

        copia.Total.Should().Be(1);
        copia.ConsultaUtc.Should().Be(A(13));
        Encoding.UTF8.GetString(copia.Contenido).Should().Contain("Ana Pérez").And.NotContain("Luis Gil")
            .And.Contain("Consulta iniciada · 09/11/2026 13:00:00 +01:00").And.Contain("Fin de lista · 1 personas");
        traza.Filas.Should().ContainSingle("lo anotado es lo que se entrega").Which.Filas.Should().Be(1);
    }

    [Fact]
    public async Task Evacuacion_no_entrega_un_nombre_de_Empresa_que_se_oculta_mientras_se_registra()
    {
        Entrada(_contratoA, _ana, A(8));
        var mediador = new MediatorFalso { Respuesta = await Porteria(_portero).Handle(new(_centroA.Id), default) };
        var antes = (PresentesAhoraDto)mediador.Respuesta!;
        var traza = new RegistroExportacionFalso
        {
            AlRegistrar = () => mediador.Respuesta = antes with
            {
                Presentes = [antes.Presentes.Single() with { EmpresaContratista = null }]
            }
        };
        var handler = new ObtenerListaEvacuacionEnPorteriaQueryHandler(new Puerta(CapacidadInbound.ControlarAcceso),
            mediador, _contratos, new InvalidadorAlcanceInerte(), new UsuarioActual(_portero),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_portero)), _tenant, traza, new RelojLista(), new NombresParaEvacuacion(_empresas));

        (await handler.Handle(new(_centroA.Id), default)).Should().BeNull();
    }

    [Theory]
    [InlineData("cambia de razón social")]
    [InlineData("deja de poder leerse")]
    public async Task Evacuacion_no_entrega_el_nombre_anterior_de_una_Empresa_de_la_que_ya_no_queda_nadie(string cambio)
    {
        Entrada(_contratoA, _ana, A(8));
        var mediador = new MediatorFalso { Respuesta = await Porteria(_portero).Handle(new(_centroA.Id), default) };
        var antes = (PresentesAhoraDto)mediador.Respuesta!;
        var traza = new RegistroExportacionFalso
        {
            AlRegistrar = () =>
            {
                mediador.Respuesta = antes with { Total = 0, Presentes = [] };
                if (cambio == "cambia de razón social")
                    _montajes.Actualizar("Montajes del Ebro S.L.", _montajes.Cif);
                else
                    _empresas.ListaEmpresas.Remove(_montajes);
            }
        };
        var handler = new ObtenerListaEvacuacionEnPorteriaQueryHandler(new Puerta(CapacidadInbound.ControlarAcceso),
            mediador, _contratos, new InvalidadorAlcanceInerte(), new UsuarioActual(_portero),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_portero)), _tenant, traza, new RelojLista(), new NombresParaEvacuacion(_empresas));

        (await handler.Handle(new(_centroA.Id), default)).Should().BeNull();
    }

    [Fact]
    public async Task Evacuacion_del_Centro_no_entrega_el_nombre_de_una_Empresa_que_sale_de_la_cartera_y_de_la_que_no_queda_nadie()
    {
        Entrada(_contratoA, _ana, A(8));
        var empresasVisibles = new List<Guid> { _montajes.Id };
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_centroA.Id],
            empresaIdsVisibles: empresasVisibles);
        var mediador = new MediatorFalso { Respuesta = await Gestor(alcance: cartera).Handle(new(_centroA.Id), default) };
        var antes = (PresentesAhoraDto)mediador.Respuesta!;
        antes.Presentes.Single().EmpresaContratista.Should().Be(_montajes.RazonSocial);
        var traza = new RegistroExportacionFalso
        {
            AlRegistrar = () =>
            {
                mediador.Respuesta = antes with { Total = 0, Presentes = [] };
                empresasVisibles.Clear();
            }
        };
        var handler = new ObtenerListaEvacuacionDelCentroQueryHandler(new Puerta(CapacidadInbound.LeerInbound), mediador,
            _contratos, new InvalidadorAlcanceInerte(), new UsuarioActual(_portero),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_portero)), _tenant, traza, new RelojLista(), new NombresParaEvacuacion(_empresas), cartera);

        (await handler.Handle(new(_centroA.Id), default)).Should().BeNull();
    }

    [Fact]
    public async Task Evacuacion_compara_los_nombres_sin_recorrer_la_segunda_lista_por_cada_persona()
    {
        for (var i = 0; i < 40; i++)
            Entrada(_contratoA, Guid.NewGuid(), A(8), $"Persona {i:00}");
        var mediador = new MediatorFalso { Respuesta = await Porteria(_portero).Handle(new(_centroA.Id), default) };
        var antes = (PresentesAhoraDto)mediador.Respuesta!;
        var segunda = new ListaQueCuentaRecorridos<PresenteAhoraDto>(antes.Presentes);
        var traza = new RegistroExportacionFalso
        {
            AlRegistrar = () => mediador.Respuesta = antes with { Presentes = segunda }
        };
        var handler = new ObtenerListaEvacuacionEnPorteriaQueryHandler(new Puerta(CapacidadInbound.ControlarAcceso),
            mediador, _contratos, new InvalidadorAlcanceInerte(), new UsuarioActual(_portero),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_portero)), _tenant, traza, new RelojLista(), new NombresParaEvacuacion(_empresas));

        (await handler.Handle(new(_centroA.Id), default)).Should().NotBeNull();
        segunda.Recorridos.Should().BeInRange(1, 2);
    }

    private sealed class ListaQueCuentaRecorridos<T>(IReadOnlyList<T> interior) : IReadOnlyList<T>
    {
        public int Recorridos { get; private set; }
        public int Count => interior.Count;
        public T this[int index] => interior[index];
        public IEnumerator<T> GetEnumerator()
        {
            Recorridos++;
            return interior.GetEnumerator();
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public async Task Evacuacion_no_permite_simular_otras_filas_y_respeta_las_Empresas_ocultas()
    {
        Entrada(_contratoA, _ana, A(8), "Ana\r\n[ ] Otra\u2028fila\u202e");
        var cartera = new AlcanceDatosServiceFalso(tieneAccesoTotal: false, centroIdsVisibles: [_centroA.Id], empresaIdsVisibles: []);
        var mediador = new MediatorFalso { Respuesta = await Gestor(alcance: cartera).Handle(new(_centroA.Id), default) };
        var handler = new ObtenerListaEvacuacionDelCentroQueryHandler(new Puerta(CapacidadInbound.LeerInbound), mediador,
            _contratos, new InvalidadorAlcanceInerte(), new UsuarioActual(_portero),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_portero)), _tenant, _salidas, new RelojLista(), new NombresParaEvacuacion(_empresas), cartera);

        var copia = await handler.Handle(new(_centroA.Id), default);
        var texto = Encoding.UTF8.GetString(copia!.Contenido);
        texto.Should().NotContain(_montajes.RazonSocial).And.Contain("Empresa no disponible")
            .And.NotContain("\u2028").And.NotContain("\u202e");
        texto.Split('\n').Count(l => l.StartsWith("[ ]", StringComparison.Ordinal)).Should().Be(1);
        mediador.Enviados.Should().HaveCount(2).And.OnlyContain(q => q.Equals(new ObtenerPresentesAhoraDelCentroQuery(_centroA.Id)));
        _salidas.Filas.Single().Criterios["origen"].Should().Be("centro");
    }

    [Fact]
    public async Task Evacuacion_no_entrega_copia_si_cambia_la_autorizacion_mientras_se_registra()
    {
        Entrada(_contratoA, _ana, A(8));
        var mediador = new MediatorFalso { Respuesta = await Porteria(_portero).Handle(new(_centroA.Id), default) };
        var traza = new RegistroExportacionFalso
        {
            AlRegistrar = () => mediador.Respuesta = PresentesAhoraDto.Vacio(_centroA.Id)
        };
        var handler = new ObtenerListaEvacuacionEnPorteriaQueryHandler(new Puerta(CapacidadInbound.ControlarAcceso),
            mediador, _contratos, new InvalidadorAlcanceInerte(), new UsuarioActual(_portero),
            new ActorAuditoriaFijoFalso(ActorAuditoria.Normal(_portero)), _tenant, traza, new RelojLista(), new NombresParaEvacuacion(_empresas));
        (await handler.Handle(new(_centroA.Id), default)).Should().BeNull();
        traza.Filas.Should().ContainSingle();
        _contratos.InstantaneasAbiertas.Should().Be(2);
    }

    [Fact]
    public async Task Evacuacion_exige_persona_identificada_y_falla_cerrada_sin_traza()
    {
        Entrada(_contratoA, _ana, A(8));
        foreach (var actor in new[]
        {
            ActorAuditoria.SinResolver, ActorAuditoria.Normal(Guid.NewGuid()),
            new ActorAuditoria(_portero, Guid.NewGuid(), TipoViaAcceso.Normal, null),
            new ActorAuditoria(_portero, null, TipoViaAcceso.SesionPrivilegiada, Guid.NewGuid())
        })
            (await CopiaPorteria(_centroA.Id, actor)).Should().BeNull();

        _salidas.Filas.Should().BeEmpty();
        await FluentActions.Awaiting(() => CopiaPorteria(_centroA.Id, registro: new RegistroExportacionFalso { Falla = true }))
            .Should().ThrowAsync<InvalidOperationException>();
    }
}
