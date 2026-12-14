use lan_mouse_proto::{
    CLIPBOARD_CHUNK_SIZE, MAX_CLIPBOARD_CHUNKS, MAX_CLIPBOARD_SIZE, ProtoEvent,
};
use std::{
    collections::HashMap,
    sync::atomic::{AtomicU32, Ordering},
    time::{Duration, Instant},
};

static NEXT_TRANSFER_ID: AtomicU32 = AtomicU32::new(1);

const TRANSFER_TIMEOUT: Duration = Duration::from_secs(15);
const MAX_INCOMPLETE_TRANSFERS: usize = 4;

pub(crate) fn clipboard_events(text: &str) -> Option<Vec<ProtoEvent>> {
    let bytes = text.as_bytes();
    if bytes.len() > MAX_CLIPBOARD_SIZE {
        return None;
    }

    let transfer_id = NEXT_TRANSFER_ID.fetch_add(1, Ordering::Relaxed);
    let chunks = if bytes.is_empty() {
        vec![&[][..]]
    } else {
        bytes.chunks(CLIPBOARD_CHUNK_SIZE).collect()
    };
    let count = u16::try_from(chunks.len()).ok()?;

    Some(
        chunks
            .into_iter()
            .enumerate()
            .map(|(index, data)| ProtoEvent::ClipboardChunk {
                transfer_id,
                index: index as u16,
                count,
                data: data.to_vec(),
            })
            .collect(),
    )
}

#[derive(Default)]
pub(crate) struct ClipboardAssembler {
    transfers: HashMap<u32, Transfer>,
}

struct Transfer {
    count: u16,
    chunks: Vec<Option<Vec<u8>>>,
    size: usize,
    updated: Instant,
}

impl ClipboardAssembler {
    pub(crate) fn push(
        &mut self,
        transfer_id: u32,
        index: u16,
        count: u16,
        data: Vec<u8>,
    ) -> Option<String> {
        let now = Instant::now();
        self.transfers
            .retain(|_, transfer| now.duration_since(transfer.updated) < TRANSFER_TIMEOUT);

        if count == 0
            || count as usize > MAX_CLIPBOARD_CHUNKS
            || index >= count
            || data.len() > CLIPBOARD_CHUNK_SIZE
        {
            return None;
        }

        if !self.transfers.contains_key(&transfer_id) {
            if self.transfers.len() >= MAX_INCOMPLETE_TRANSFERS {
                if let Some(oldest) = self
                    .transfers
                    .iter()
                    .min_by_key(|(_, transfer)| transfer.updated)
                    .map(|(id, _)| *id)
                {
                    self.transfers.remove(&oldest);
                }
            }
            self.transfers.insert(
                transfer_id,
                Transfer {
                    count,
                    chunks: std::iter::repeat_with(|| None)
                        .take(count as usize)
                        .collect(),
                    size: 0,
                    updated: now,
                },
            );
        }

        let mut invalid = false;
        let mut complete = false;
        if let Some(transfer) = self.transfers.get_mut(&transfer_id) {
            if transfer.count != count {
                invalid = true;
            } else if let Some(existing) = transfer.chunks[index as usize].as_ref() {
                invalid = existing != &data;
                transfer.updated = now;
            } else {
                transfer.size += data.len();
                if transfer.size > MAX_CLIPBOARD_SIZE {
                    invalid = true;
                } else {
                    transfer.chunks[index as usize] = Some(data);
                    transfer.updated = now;
                    complete = transfer.chunks.iter().all(Option::is_some);
                }
            }
        }

        if invalid {
            self.transfers.remove(&transfer_id);
            return None;
        }
        if !complete {
            return None;
        }

        let transfer = self.transfers.remove(&transfer_id)?;
        let mut bytes = Vec::with_capacity(transfer.size);
        for chunk in transfer.chunks.into_iter().flatten() {
            bytes.extend(chunk);
        }
        String::from_utf8(bytes).ok()
    }
}
