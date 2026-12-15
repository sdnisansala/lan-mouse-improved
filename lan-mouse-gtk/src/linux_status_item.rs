use std::cell::RefCell;

use adw::prelude::*;
use async_channel::{Receiver, Sender};
use gtk::{gio, glib};
use ksni::{Tray, blocking::Handle, blocking::TrayMethods, menu::{MenuItem, StandardItem}};

use crate::window::Window;

#[derive(Clone, Copy, Debug)]
pub enum TrayEvent {
    Show,
    Quit,
}

struct LanMouseTray {
    events: Sender<TrayEvent>,
}

impl LanMouseTray {
    fn send(&self, event: TrayEvent) {
        let _ = self.events.try_send(event);
    }
}

impl Tray for LanMouseTray {
    fn id(&self) -> String {
        "de.feschber.LanMouse".into()
    }

    fn title(&self) -> String {
        "Lan Mouse".into()
    }

    fn icon_name(&self) -> String {
        "de.feschber.LanMouse".into()
    }

    fn activate(&mut self, _x: i32, _y: i32) {
        self.send(TrayEvent::Show);
    }

    fn menu(&self) -> Vec<MenuItem<Self>> {
        vec![
            StandardItem {
                label: "Show Lan Mouse".into(),
                activate: Box::new(|tray: &mut LanMouseTray| tray.send(TrayEvent::Show)),
                ..Default::default()
            }
            .into(),
            MenuItem::Separator,
            StandardItem {
                label: "Quit Lan Mouse".into(),
                activate: Box::new(|tray: &mut LanMouseTray| tray.send(TrayEvent::Quit)),
                ..Default::default()
            }
            .into(),
        ]
    }

    fn watcher_offline(&self, reason: ksni::OfflineReason) -> bool {
        log::warn!("system tray host is unavailable ({reason:?}); showing Lan Mouse window");
        self.send(TrayEvent::Show);
        true
    }
}

struct LinuxStatusItem {
    // Keep the app alive after the window is hidden.
    _hold: gio::ApplicationHoldGuard,
    // Keep the tray service registered for the lifetime of the app.
    _handle: Handle<LanMouseTray>,
}

thread_local! {
    static STATUS_ITEM: RefCell<Option<LinuxStatusItem>> = const { RefCell::new(None) };
}

pub fn setup(app: &adw::Application, window: &Window) -> Option<Receiver<TrayEvent>> {
    let (events_tx, events_rx) = async_channel::unbounded();
    let tray = LanMouseTray { events: events_tx };

    match tray.assume_sni_available(true).spawn() {
        Ok(handle) => {
            STATUS_ITEM.with(|item| {
                *item.borrow_mut() = Some(LinuxStatusItem {
                    _hold: app.hold(),
                    _handle: handle,
                });
            });
            window.connect_close_request(|window| {
                window.set_visible(false);
                glib::Propagation::Stop
            });
            Some(events_rx)
        }
        Err(error) => {
            log::warn!("could not register the Lan Mouse tray icon: {error}");
            None
        }
    }
}
