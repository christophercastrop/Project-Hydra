using CaeManager.Application.Inbound.Autorizacion;
using CaeManager.Application.Inbound.ConfiguracionTenant;
using CaeManager.Application.Inbound.ReglasAviso;
using CaeManager.Application.Tests.Clientes;
using CaeManager.Domain.Common;
using CaeManager.Domain.Inbound.Configuracion;
using FluentAssertions;
using Xunit;

namespace CaeManager.Application.Tests.Inbound.ReglasAviso;

public sealed class ReglasAvisoInboundTests
{
    private readonly Guid _visible = Guid.NewGuid();
    private readonly Guid _otro = Guid.NewGuid();
    private readonly Guid _oculto = Guid.NewGuid();
    private readonly DatosReglasAviso _datos = new();

    private async Task<ReglasAvisoDto> LeerAsync(CursorAvisos? cursor = null) =>
        (await _datos.Send(new ObtenerReglasAvisoInboundQuery(cursor))).Valor;

    private Task<Result> GuardarAsync(AccionReglaAviso accion, ReglaAvisoDto? regla, AjustesReglaAviso? ajustes = null) =>
        _datos.Send(new GuardarReglaAvisoInboundCommand(accion, regla?.Referencia, ajustes));

    private ReglaAvisoTenantInbound Preparar()
    {
        _datos.Catalogo.AddRange([
            new() { Id = _visible, Nombre = "Norte" },
            new() { Id = _otro, Nombre = "Norte" },
            new() { Id = _oculto, Nombre = "Sur" },
        ]);
        _datos.Cartera = new AlcanceDatosServiceFalso(false, centroIdsParaGestion: [_visible, _otro]);
        var regla = ReglaAvisoTenantInbound.Propia("Propia", PautaAvisoInbound.Vencimiento(10),
            DiaDeNegocio.Hoy(), false, [_visible, _oculto], new HashSet<Guid> { _visible, _oculto });
        _datos.Agregar(regla);
        return regla;
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Sin_gestion_o_sin_linea_no_hay_lectura_ni_escritura(bool gestion, bool linea)
    {
        _datos.Gestion = gestion;
        _datos.Linea = linea;
        var lectura = await _datos.Send(new ObtenerReglasAvisoInboundQuery());
        lectura.Error.Should().Be(gestion ? ConfiguracionInboundErrores.SinLineaInbound : AutorizacionInboundErrores.SinCapacidad);
        var resultado = await GuardarAsync(AccionReglaAviso.Crear, null);
        resultado.Error.Should().Be(gestion ? ConfiguracionInboundErrores.SinLineaInbound : AutorizacionInboundErrores.SinCapacidad);
        _datos.Guardados.Should().Be(0);
    }

    [Theory]
    [InlineData(AccionReglaAviso.Editar)]
    [InlineData(AccionReglaAviso.Pausar)]
    [InlineData(AccionReglaAviso.Reanudar)]
    [InlineData(AccionReglaAviso.Retirar)]
    public async Task La_cartera_parcial_solo_consulta_las_reglas_que_no_cubre_por_entero(AccionReglaAviso accion)
    {
        var regla = Preparar();
        if (accion == AccionReglaAviso.Reanudar)
            regla.CambiarEstado(false, DiaDeNegocio.Hoy());
        var pantalla = (await LeerAsync())!;
        pantalla.PuedeElegirTodos.Should().BeFalse();
        pantalla.Centros.Select(c => c.Id).Should().BeEquivalentTo([_visible, _otro]);
        pantalla.Reglas.Should().OnlyContain(r => r.SoloLectura);
        var vista = pantalla.Reglas.Single(r => !r.Ajustes.DeSerie);
        vista.Ajustes.Centros.Should().Equal(_visible);
        var ajustes = accion == AccionReglaAviso.Editar
            ? vista.Ajustes with { DiasUmbral = 20, PorCorreo = false, AlIniciarSesion = true, Cuerpo = "Otro", Centros = [_otro] }
            : null;

        (await GuardarAsync(accion, vista, ajustes)).Error.Should().Be(ErroresReglaAviso.Ocultos);
        regla.Revision.Should().Be(vista.Referencia.Revision);
        regla.Retirada.Should().BeFalse();
        regla.Centros.Select(c => c.CentroId).Should().BeEquivalentTo([_visible, _oculto]);
        _datos.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task Una_regla_sin_centros_vivos_solo_es_accesible_si_se_ven_todos_los_centros_vivos()
    {
        var regla = Preparar();
        _datos.Catalogo.RemoveAll(c => c.Id != _otro);
        _datos.Catalogo.Add(new() { Id = Guid.NewGuid(), Nombre = "Este" });
        var referencia = new ReferenciaReglaAviso(regla.Id, null, regla.Revision);
        (await LeerAsync())!.Reglas.Should().NotContain(r => r.Referencia == referencia);
        (await _datos.Send(new GuardarReglaAvisoInboundCommand(AccionReglaAviso.Retirar, referencia)))
            .Error.Should().Be(ConfiguracionInboundErrores.Conflicto);
        _datos.Cartera = new AlcanceDatosServiceFalso();
        var vista = (await LeerAsync())!.Reglas.Single(r => r.Referencia == referencia);
        vista.SoloLectura.Should().BeFalse();
        (await GuardarAsync(AccionReglaAviso.Editar, vista, vista.Ajustes with { Centros = [_otro] })).EsExitoso.Should().BeTrue();
    }

    [Fact]
    public async Task Una_serie_inicial_para_todos_no_se_materializa_con_cartera_parcial()
    {
        Preparar();
        var serie = (await LeerAsync())!.Reglas.First(r => r.Ajustes.DeSerie);
        (await GuardarAsync(AccionReglaAviso.Pausar, serie)).Error.Should().Be(ErroresReglaAviso.Ocultos);
        _datos.Filas.Should().NotContain(r => r.DeSerie);
    }

    [Fact]
    public async Task Una_cartera_parcial_gestiona_su_regla_completa_pero_no_puede_ampliarla_fuera_de_la_cartera()
    {
        Preparar();
        var ajustes = (await LeerAsync())!.Reglas.Single(r => !r.Ajustes.DeSerie).Ajustes with { Nombre = "Local" };
        (await GuardarAsync(AccionReglaAviso.Crear, null, ajustes)).EsExitoso.Should().BeTrue();
        async Task<ReglaAvisoDto> LocalAsync() => (await LeerAsync())!.Reglas.Single(r => r.Ajustes.Nombre == "Local");
        var local = await LocalAsync();
        local.SoloLectura.Should().BeFalse();
        (await GuardarAsync(AccionReglaAviso.Editar, local, ajustes with { Centros = [_oculto] }))
            .Error.Should().Be(ErroresReglaAviso.Seleccion);
        (await GuardarAsync(AccionReglaAviso.Editar, local, ajustes with { Centros = [_otro] })).EsExitoso.Should().BeTrue();
        (await LocalAsync()).Ajustes.Centros.Should().Equal(_otro);
        (await GuardarAsync(AccionReglaAviso.Pausar, await LocalAsync())).EsExitoso.Should().BeTrue();
        (await GuardarAsync(AccionReglaAviso.Reanudar, await LocalAsync())).EsExitoso.Should().BeTrue();
        (await GuardarAsync(AccionReglaAviso.Retirar, await LocalAsync())).EsExitoso.Should().BeTrue();
        _datos.Filas.Single(r => r.Nombre == "Local").Retirada.Should().BeTrue();
    }

    [Fact]
    public async Task Las_bajas_no_cuentan_como_seleccion_y_sus_vinculos_solo_se_quitan_al_elegir_todos()
    {
        var regla = Preparar();
        _datos.Catalogo.RemoveAll(c => c.Id != _otro);
        var pantalla = (await LeerAsync())!;
        pantalla.PuedeElegirTodos.Should().BeTrue();
        var vista = pantalla.Reglas.Single(r => !r.Ajustes.DeSerie);
        vista.SoloLectura.Should().BeFalse();
        vista.Ajustes.Centros.Should().BeEmpty();
        (await GuardarAsync(AccionReglaAviso.Editar, vista, vista.Ajustes)).Error.Should().Be(ErroresReglaAviso.Seleccion);
        (await GuardarAsync(AccionReglaAviso.Editar, vista, vista.Ajustes with { Centros = [_visible] }))
            .Error.Should().Be(ErroresReglaAviso.Seleccion);
        (await GuardarAsync(AccionReglaAviso.Editar, vista, vista.Ajustes with { Centros = [_otro] })).EsExitoso.Should().BeTrue();
        regla.Centros.Select(c => c.CentroId).Should().BeEquivalentTo([_visible, _oculto, _otro]);
        var actual = (await LeerAsync())!.Reglas.Single(r => !r.Ajustes.DeSerie);
        actual.Ajustes.Centros.Should().Equal(_otro);
        (await GuardarAsync(AccionReglaAviso.Editar, actual, actual.Ajustes with { TodosLosCentros = true, Centros = [] }))
            .EsExitoso.Should().BeTrue();
        regla.Centros.Should().BeEmpty();
    }

    [Fact]
    public void La_peticion_de_guardado_no_admite_la_visibilidad_del_navegador()
    {
        Type[] tipos = [typeof(GuardarReglaAvisoInboundCommand), typeof(ReferenciaReglaAviso), typeof(AjustesReglaAviso)];
        tipos.SelectMany(t => t.GetProperties()).Should().NotContain(p => p.Name == "VisibilidadCompleta");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cambiar_entre_todos_y_algunos_exige_ver_incluso_los_centros_sin_vinculo(bool todos)
    {
        _datos.Catalogo.Add(new() { Id = _visible, Nombre = "Norte" });
        _datos.Cartera = new AlcanceDatosServiceFalso(false, centroIdsParaGestion: [_visible]);
        var regla = ReglaAvisoTenantInbound.Propia("Propia", PautaAvisoInbound.Vencimiento(10),
            DiaDeNegocio.Hoy(), todos, todos ? [] : [_visible], new HashSet<Guid> { _visible });
        _datos.Agregar(regla);
        var vista = (await LeerAsync())!.Reglas.Single(r => r.Referencia.Id == regla.Id);
        var cambios = vista.Ajustes with { Nombre = "Cambio", TodosLosCentros = !todos, Centros = todos ? [_visible] : [] };

        _datos.Catalogo.Add(new() { Id = _oculto, Nombre = "Sur" });
        (await GuardarAsync(AccionReglaAviso.Editar, vista, cambios)).Error.Should().Be(ErroresReglaAviso.Ocultos);
        regla.Revision.Should().Be(vista.Referencia.Revision);
        regla.Nombre.Should().Be("Propia");
        regla.TodosLosCentros.Should().Be(todos);
        _datos.Guardados.Should().Be(0);

        _datos.Cartera = new AlcanceDatosServiceFalso(false, centroIdsParaGestion: [_visible, _oculto]);
        (await GuardarAsync(AccionReglaAviso.Editar, vista, cambios)).EsExitoso.Should().BeTrue();
        regla.TodosLosCentros.Should().Be(!todos);
        _datos.Guardados.Should().Be(1);
    }

    [Fact]
    public async Task La_creacion_para_todos_exige_ver_todos_los_centros_del_tenant()
    {
        Preparar();
        var ajustes = (await LeerAsync())!.Reglas.Single(r => !r.Ajustes.DeSerie).Ajustes;
        var todos = ajustes with { Nombre = "Nueva", TodosLosCentros = true, Centros = [] };
        (await GuardarAsync(AccionReglaAviso.Crear, null, todos)).Error.Should().Be(ErroresReglaAviso.Ocultos);
        _datos.Guardados.Should().Be(0);
    }

    [Fact]
    public async Task El_nombre_admite_200_caracteres_unicode_y_rechaza_exceso_y_controles_antes_de_modificar()
    {
        var regla = Preparar();
        _datos.Cartera = new AlcanceDatosServiceFalso();
        var vista = (await LeerAsync())!.Reglas.Single(r => !r.Ajustes.DeSerie);
        var limite = new string('a', 199) + "\U0001F4C5";
        foreach (var nombre in new[] { limite + "a", "Aviso\t", "Aviso\u0085hoy", " " })
        {
            var ajustes = vista.Ajustes with { Nombre = nombre };
            (await GuardarAsync(AccionReglaAviso.Crear, null, ajustes)).Error.Should().Be(ErroresReglaAviso.Nombre);
            (await GuardarAsync(AccionReglaAviso.Editar, vista, ajustes)).Error.Should().Be(ErroresReglaAviso.Nombre);
        }
        _datos.Descartes.Should().Be(0);
        _datos.Guardados.Should().Be(0);
        regla.Revision.Should().Be(vista.Referencia.Revision);
        (await GuardarAsync(AccionReglaAviso.Editar, vista, vista.Ajustes with { Nombre = limite })).EsExitoso.Should().BeTrue();
        regla.Nombre.Should().Be(limite);
    }

    [Fact]
    public async Task Una_regla_ajena_a_la_cartera_no_se_lee_ni_se_pausa_aunque_se_conozca_su_id()
    {
        var regla = Preparar();
        var vista = (await LeerAsync())!.Reglas.Single(r => r.Referencia.Id == regla.Id);
        _datos.Cartera = new AlcanceDatosServiceFalso(false, centroIdsParaGestion: [_otro]);
        (await LeerAsync())!.Reglas.Should().NotContain(r => r.Referencia.Id == regla.Id);
        (await GuardarAsync(AccionReglaAviso.Pausar, vista)).EsFallido.Should().BeTrue();
        regla.Activa.Should().BeTrue();
        _datos.Cartera = new AlcanceDatosServiceFalso(false);
        (await _datos.Send(new ObtenerReglasAvisoInboundQuery())).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
        (await GuardarAsync(AccionReglaAviso.Pausar, vista)).Error.Should().Be(AutorizacionInboundErrores.SinCapacidad);
    }

    [Fact]
    public async Task La_creacion_rechaza_serie_falsa_empresa_y_seleccion_vacia()
    {
        var propios = (await LeerAsync())!.Reglas.First(r => r.Ajustes.Disparador == DisparadorAvisoInbound.Vencimiento)
            .Ajustes with
        { Nombre = "Propia", DeSerie = false };
        (await GuardarAsync(AccionReglaAviso.Crear, null, propios with { DeSerie = true })).EsFallido.Should().BeTrue();
        (await GuardarAsync(AccionReglaAviso.Crear, null, propios with { ParaEmpresa = true })).Error.Should().Be(ErroresReglaAviso.Empresa);
        (await GuardarAsync(AccionReglaAviso.Crear, null, propios with { Centros = [_visible] })).Error.Should().Be(ErroresReglaAviso.Invalida);
        (await GuardarAsync(AccionReglaAviso.Crear, null, propios with { TodosLosCentros = false })).Error.Should().Be(ErroresReglaAviso.Seleccion);
        (await GuardarAsync(AccionReglaAviso.Crear, null, propios)).EsExitoso.Should().BeTrue();
        _datos.Filas.Should().ContainSingle().Which.DeSerie.Should().BeFalse();
    }

    [Fact]
    public async Task La_pantalla_expone_el_modo_de_DocumentoCaducado_aunque_no_haya_filas()
    {
        (await LeerAsync())!.DocumentoCaducadoActivo.Should().BeTrue();
        _datos.CaducidadesActivas = false;
        (await LeerAsync())!.DocumentoCaducadoActivo.Should().BeFalse();
    }

    [Fact]
    public async Task Guardar_la_serie_sin_cambios_la_materializa_y_conserva_su_identidad()
    {
        var pantalla = (await LeerAsync())!;
        pantalla.Reglas.Should().HaveCount(5);
        var serie = pantalla.Reglas.Single(r => r.Ajustes.Disparador == DisparadorAvisoInbound.EstadoDelRequerimiento);
        (await GuardarAsync(AccionReglaAviso.Editar, serie, serie.Ajustes)).EsExitoso.Should().BeTrue();
        var fila = _datos.Filas.Should().ContainSingle().Which;
        var actual = (await LeerAsync())!.Reglas.Single(r => r.Referencia.Id == fila.Id);
        (await GuardarAsync(AccionReglaAviso.Pausar, actual)).EsExitoso.Should().BeTrue();
        (await GuardarAsync(AccionReglaAviso.Pausar, serie)).Error.Should().Be(ConfiguracionInboundErrores.Conflicto);

        var guardada = (await LeerAsync())!.Reglas.Single(r => !r.Activa);
        foreach (var falsa in new[]
        {
            guardada.Ajustes with { DeSerie = false },
            guardada.Ajustes with { Nombre = "Otro" },
            guardada.Ajustes with { Disparador = DisparadorAvisoInbound.DocumentoNuevo },
        })
            (await GuardarAsync(AccionReglaAviso.Editar, guardada, falsa)).EsFallido.Should().BeTrue();

        (await GuardarAsync(AccionReglaAviso.Retirar, guardada)).EsFallido.Should().BeTrue();
        _datos.Guardados.Should().Be(2);
    }

    [Fact]
    public async Task Un_cambio_identico_no_guarda_ni_genera_historial_y_la_version_obsoleta_no_sobrescribe()
    {
        var regla = Preparar();
        _datos.Cartera = new AlcanceDatosServiceFalso();
        var vista = (await LeerAsync())!.Reglas.Single(r => !r.Ajustes.DeSerie);
        (await GuardarAsync(AccionReglaAviso.Editar, vista, vista.Ajustes)).EsExitoso.Should().BeTrue();
        _datos.Guardados.Should().Be(0);
        regla.Revision.Should().Be(vista.Referencia.Revision);

        (await GuardarAsync(AccionReglaAviso.Pausar, vista)).EsExitoso.Should().BeTrue();
        (await GuardarAsync(AccionReglaAviso.Retirar, vista)).Error.Should().Be(ConfiguracionInboundErrores.Conflicto);
        regla.Retirada.Should().BeFalse();
        _datos.Guardados.Should().Be(1);
    }

    [Fact]
    public async Task La_carrera_al_guardar_descarta_los_cambios_y_devuelve_conflicto()
    {
        Preparar();
        _datos.Cartera = new AlcanceDatosServiceFalso();
        var vista = (await LeerAsync())!.Reglas.Single(r => !r.Ajustes.DeSerie);
        _datos.Conflicto = true;
        (await GuardarAsync(AccionReglaAviso.Pausar, vista)).Error.Should().Be(ConfiguracionInboundErrores.Conflicto);
        _datos.Descartes.Should().Be(1);
    }

    [Fact]
    public async Task El_historial_desempata_por_id_y_no_repite_el_ultimo_cambio()
    {
        var regla = Preparar();
        for (var i = 0; i <= ObtenerReglasAvisoInboundQuery.TamanoPagina; i++)
            _datos.Historial.Add(new() { Id = Guid.NewGuid(), ReglaId = regla.Id, FechaUtc = DateTime.UnixEpoch, Accion = AccionReglaAviso.Editar });

        var primera = (await LeerAsync())!;
        primera.Siguiente.Should().NotBeNull();
        var segunda = (await LeerAsync(primera.Siguiente))!;
        segunda.Siguiente.Should().BeNull();
        segunda.Historial.Should().ContainSingle();
        primera.Historial.Concat(segunda.Historial).Should().BeEquivalentTo(_datos.Historial);
    }
}
