using CaeManager.Domain.Inbound.Configuracion;
using FluentAssertions;
using Xunit;

namespace CaeManager.Domain.Tests.Inbound.Configuracion;

public class AvisosProgramadosInboundTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 14);

    [Fact]
    public void Las_cinco_reglas_de_serie_conservan_identidad_y_origen_al_ajustar_pausar_y_reanudar()
    {
        var reglas = ReglaAvisoTenantInbound.DeSerieIniciales(Hoy);
        reglas.Should().HaveCount(5).And.OnlyHaveUniqueItems(r => r.Id);
        foreach (var regla in reglas)
        {
            regla.Id.Version.Should().Be(7);
            regla.ParaMotor().Id.Should().Be(regla.Id);
            regla.DeSerie.Should().BeTrue();
            regla.PorCorreo.Should().BeTrue();
            regla.AlIniciarSesion.Should().BeTrue();
            Assert.Throws<InvalidOperationException>(() => regla.Editar("Otra", regla.ParaMotor().Pauta, Hoy));
            Assert.Throws<InvalidOperationException>(() => regla.Editar(regla.Nombre, PautaAvisoInbound.DocumentoNuevo(), Hoy));
            Assert.Throws<InvalidOperationException>(regla.Retirar);
        }

        var ola = reglas.Single(r => r.DiasUmbral == 15);
        ola.Editar(ola.Nombre, PautaAvisoInbound.Vencimiento(10, 2), Hoy.AddDays(1));
        ola.CambiarEstado(false, Hoy.AddDays(2));
        ola.ParaMotor().Activa.Should().BeFalse();
        ola.ActivaDesde.Should().Be(Hoy.AddDays(1));
        ola.CambiarEstado(true, Hoy.AddDays(3));
        ola.ParaMotor().ActivaDesde.Should().Be(Hoy.AddDays(3));
        ola.ParaMotor().Pauta.DiasUmbral.Should().Be(10);
        ola.Revision.Should().Be(4);
    }

    [Fact]
    public void Una_regla_propia_retirada_conserva_los_avisos_y_no_se_reactiva()
    {
        var regla = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Hoy, todosLosCentros: true);
        regla.Editar("Estados", PautaAvisoInbound.PorEstado(3, EstadoParaAvisoInbound.EnTolerancia), Hoy);
        regla.ParaMotor().Pauta.Estados.Should().Equal(EstadoParaAvisoInbound.EnTolerancia);
        var grupo = new GrupoDestinoAvisoInbound();
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Hoy, Hoy.AddDays(2));
        regla.Retirar();
        regla.ParaMotor().Activa.Should().BeFalse();
        aviso.ReglaId.Should().Be(regla.Id);
        Assert.Throws<InvalidOperationException>(() => regla.CambiarEstado(true, Hoy));
        Assert.Throws<InvalidOperationException>(() => AvisoProgramadoInbound.Programar(grupo.Id, regla, Guid.NewGuid(), Hoy));
    }

    [Fact]
    public void Solo_el_resumen_omite_el_hecho_y_no_se_recuperan_dias_anteriores_al_alta()
    {
        var grupo = new GrupoDestinoAvisoInbound();
        var resumen = ReglaAvisoTenantInbound.DeSerieIniciales(Hoy).Single(r => r.DiaResumen != null);
        var propia = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Hoy, todosLosCentros: true);
        Assert.Throws<ArgumentException>(() => AvisoProgramadoInbound.Programar(grupo.Id, resumen, Guid.NewGuid(), Hoy));
        Assert.Throws<ArgumentException>(() => AvisoProgramadoInbound.Programar(grupo.Id, propia, null, Hoy));
        Assert.Throws<ArgumentException>(() => AvisoProgramadoInbound.Programar(grupo.Id, propia, Guid.Empty, Hoy));
        Assert.Throws<ArgumentException>(() => AvisoProgramadoInbound.Programar(Guid.Empty, resumen, null, Hoy));
        Assert.Throws<InvalidOperationException>(() => AvisoProgramadoInbound.Programar(grupo.Id, resumen, null, Hoy.AddDays(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => AvisoProgramadoInbound.Programar(grupo.Id, resumen, null, Hoy, Hoy));
    }

    [Fact]
    public void Pasar_de_todos_los_Centros_a_solo_algunos_exige_ver_todos_los_del_Tenant_TCE()
    {
        var regla = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Hoy, todosLosCentros: true);
        var visible = Guid.NewGuid();
        var visibles = new HashSet<Guid> { visible };

        Assert.Throws<InvalidOperationException>(() =>
            regla.EditarCentrosVisibles(false, [visible], visibles, Hoy, visibilidadCompleta: false));
        regla.TodosLosCentros.Should().BeTrue();
        regla.Centros.Should().BeEmpty();
        regla.Revision.Should().Be(1);

        regla.EditarCentrosVisibles(false, [visible], visibles, Hoy, visibilidadCompleta: true);
        regla.TodosLosCentros.Should().BeFalse();
        regla.Centros.Single().CentroId.Should().Be(visible);
        regla.Revision.Should().Be(2);
    }

    [Fact]
    public void La_seleccion_solo_sustituye_los_Centros_visibles_y_el_orden_no_cambia_la_revision()
    {
        var regla = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Hoy, todosLosCentros: true);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var todos = new HashSet<Guid> { a, b };
        var parcial = new HashSet<Guid> { a };
        regla.TodosLosCentros.Should().BeTrue();
        Assert.Throws<ArgumentException>(() => ReglaAvisoTenantInbound.Propia("Carga",
            PautaAvisoInbound.DocumentoNuevo(), Hoy, todosLosCentros: false));
        Assert.Throws<ArgumentException>(() => regla.EditarCentrosVisibles(false, [], todos, Hoy, visibilidadCompleta: true));
        regla.EditarCentrosVisibles(false, [a, b], todos, Hoy, visibilidadCompleta: true);
        regla.TodosLosCentros.Should().BeFalse();
        regla.Revision.Should().Be(2);
        regla.EditarCentrosVisibles(false, [b, a, a], todos, Hoy.AddDays(1), visibilidadCompleta: true);
        regla.EditarCentrosVisibles(false, [a], parcial, Hoy, visibilidadCompleta: false);
        regla.Revision.Should().Be(2);
        Assert.Throws<ArgumentException>(() => regla.EditarCentrosVisibles(false, [b], parcial, Hoy, visibilidadCompleta: false));
        Assert.Throws<InvalidOperationException>(() => regla.EditarCentrosVisibles(true, [], parcial, Hoy, visibilidadCompleta: false));
        regla.EditarCentrosVisibles(false, [], parcial, Hoy, visibilidadCompleta: false);
        regla.Revision.Should().Be(3);
        regla.ContarCentrosNoVisibles(parcial).Should().Be(1);
        Assert.Throws<ArgumentException>(() => regla.EditarCentrosVisibles(false, [], todos, Hoy, visibilidadCompleta: true));
        regla.Centros.Single().CentroId.Should().Be(b);
        regla.Centros.Single().CreadoEl.Should().Be(Hoy);
        regla.EditarCentrosVisibles(true, [a], todos, Hoy, visibilidadCompleta: true);
        regla.TodosLosCentros.Should().BeTrue();
        regla.Centros.Should().BeEmpty();
        regla.Revision.Should().Be(4);
    }

    [Fact]
    public void Cambiar_el_canal_al_dia_siguiente_permite_volver_a_programar_el_aviso_pendiente()
    {
        var pauta = PautaAvisoInbound.Vencimiento(7);
        var regla = ReglaAvisoTenantInbound.Propia("Aviso", pauta, Hoy, todosLosCentros: true);
        var grupo = new GrupoDestinoAvisoInbound();
        var hecho = Guid.NewGuid();
        var usuario = Guid.NewGuid();
        var pendiente = AvisoProgramadoInbound.Programar(grupo.Id, regla, hecho, Hoy);
        pendiente.AgregarEntrega(regla, usuario, CanalAvisoInbound.Correo);

        regla.Editar(regla.Nombre, pauta, Hoy.AddDays(1));
        regla.EditarMensaje(false, true, regla.Asunto, regla.Cuerpo);

        regla.ActivaDesde.Should().Be(Hoy);
        regla.ParaMotor().AplicaEl(null, Hoy).Should().BeTrue();
        var nuevo = AvisoProgramadoInbound.Programar(grupo.Id, regla, hecho, pendiente.DiaPrevisto);
        nuevo.AgregarEntrega(regla, usuario, CanalAvisoInbound.InicioSesion);
        nuevo.RevisionProgramada.Should().NotBe(pendiente.RevisionProgramada);
        nuevo.Entregas.Single().Canal.Should().Be(CanalAvisoInbound.InicioSesion);
    }

    [Fact]
    public void El_mensaje_exige_canal_y_textos_y_no_se_edita_tras_la_retirada()
    {
        var regla = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Hoy, todosLosCentros: true);
        Assert.Throws<ArgumentException>(() => regla.EditarMensaje(false, false, "Asunto", "Cuerpo"));
        Assert.Throws<ArgumentException>(() => regla.EditarMensaje(true, false, " ", "Cuerpo"));
        Assert.Throws<ArgumentException>(() => regla.EditarMensaje(false, true, "Asunto", " "));
        regla.EditarMensaje(false, true, "Asunto", "Cuerpo");
        regla.EditarMensaje(false, true, "Asunto", "Cuerpo");
        regla.Revision.Should().Be(2);
        regla.Retirar();
        Assert.Throws<InvalidOperationException>(() => regla.EditarMensaje(true, true, "Otro", "Texto"));
        Assert.Throws<InvalidOperationException>(() =>
            regla.EditarCentrosVisibles(true, [], new HashSet<Guid>(), Hoy, visibilidadCompleta: true));
    }

    [Fact]
    public void El_nombre_se_valida_en_el_alta_y_la_edicion_con_su_propio_mensaje()
    {
        var pauta = PautaAvisoInbound.DocumentoNuevo();
        var nombre = new string('a', 199) + "\U0001F4E7";
        var regla = ReglaAvisoTenantInbound.Propia(nombre, pauta, Hoy, todosLosCentros: true);
        regla.Asunto.Should().Be(nombre);
        foreach (var invalido in new[] { nombre + "x", "a\tb", "a\n", "\ra", "a\u0085b", "\u00A0" })
        {
            var alta = Assert.Throws<ArgumentException>(() =>
                ReglaAvisoTenantInbound.Propia(invalido, pauta, Hoy, todosLosCentros: true));
            var edicion = Assert.Throws<ArgumentException>(() => regla.Editar(invalido, pauta, Hoy));
            foreach (var error in new[] { alta, edicion })
            {
                error.ParamName.Should().Be("nombre");
                error.Message.Should().Contain("El nombre de la regla").And.NotContainEquivalentOf("asunto");
            }
        }
        regla.Nombre.Should().Be(nombre);
        regla.Revision.Should().Be(1);
    }

    [Fact]
    public void El_mensaje_cuenta_caracteres_y_solo_admite_saltos_y_tabuladores_en_el_cuerpo()
    {
        var regla = ReglaAvisoTenantInbound.Propia("Carga", PautaAvisoInbound.DocumentoNuevo(), Hoy, todosLosCentros: true);
        var asunto = new string('a', 199) + "\U0001F4E7";
        var cuerpo = new string('b', 3997) + "\r\n\t";
        regla.EditarMensaje(true, false, asunto, cuerpo);
        foreach (var invalido in new[] { asunto + " ", "a\tb", "a\nb", "a\rb", "a\u0085b", " \t " })
            Assert.Throws<ArgumentException>(() => regla.EditarMensaje(true, false, invalido, cuerpo));
        foreach (var invalido in new[] { cuerpo + " ", "a\vb", "a\u007fb", "a\u0085b", " \t\r\n " })
            Assert.Throws<ArgumentException>(() => regla.EditarMensaje(true, false, asunto, invalido));
        regla.Revision.Should().Be(2);
    }

    [Fact]
    public void La_entrega_exige_reserva_y_solo_se_reintenta_cuando_vence()
    {
        var grupo = new GrupoDestinoAvisoInbound();
        var resumen = ReglaAvisoTenantInbound.DeSerieIniciales(Hoy).Single(r => r.DiaResumen != null);
        var aviso = AvisoProgramadoInbound.Programar(grupo.Id, resumen, null, Hoy);
        aviso.AgregarEntrega(resumen, Guid.NewGuid(), CanalAvisoInbound.Correo);
        var id = aviso.Entregas.Single().Id;
        grupo.Id.Version.Should().Be(7);
        aviso.Id.Version.Should().Be(7);
        var ahora = DateTime.UtcNow;
        Assert.Throws<InvalidOperationException>(() => aviso.ConfirmarEntrega(id, 1, ahora));
        Assert.Throws<ArgumentException>(() => aviso.Reservar(DateTime.SpecifyKind(ahora, DateTimeKind.Local)));
        aviso.Reservar(ahora);
        var vence = ahora + AvisoProgramadoInbound.LimiteReserva;
        Assert.Throws<InvalidOperationException>(() => aviso.Reservar(ahora));
        Assert.Throws<InvalidOperationException>(() => aviso.LiberarTrasFallo(vence.AddTicks(-1)));
        aviso.ReservadoEnUtc.Should().Be(ahora);
        aviso.LiberarTrasFallo(vence);
        aviso.ReservadoEnUtc.Should().BeNull();
        aviso.Reservar(vence);
        Assert.Throws<ArgumentException>(() => aviso.ConfirmarEntrega(id, 2, DateTime.SpecifyKind(ahora, DateTimeKind.Local)));
        Assert.Throws<InvalidOperationException>(() => aviso.ConfirmarEntrega(id, 2, ahora));
        Assert.Throws<InvalidOperationException>(() => aviso.ConfirmarEntrega(id, 1, vence));
        aviso.ConfirmarEntrega(id, 2, vence);
        aviso.Intentos.Should().Be(2);
        aviso.EntregadoEnUtc.Should().Be(vence);
        aviso.ReservadoEnUtc.Should().BeNull();
        Assert.Throws<InvalidOperationException>(() => aviso.Reservar(vence));
        Assert.Throws<InvalidOperationException>(() => aviso.LiberarTrasFallo(vence));
    }
}
