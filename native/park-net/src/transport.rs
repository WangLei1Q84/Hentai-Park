use crate::{
    connect::{connect, AddressPolicy},
    policy::{authorize, public_address, redirect},
    Error, Purpose, Session,
};
use bytes::Bytes;
use http::{header, HeaderMap, Method, StatusCode};
use http_body_util::{BodyExt, Full};
use hyper_util::rt::{TokioExecutor, TokioIo};
use rustls::{ClientConfig, RootCertStore};
use std::{
    collections::HashMap,
    net::IpAddr,
    sync::{Arc, Mutex},
    time::{Duration, Instant},
};
use tokio_util::sync::CancellationToken;
use url::{Position, Url};

pub const DEFAULT_USER_AGENT: &str = "Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Mobile Safari/537.36";

const POOL_IDLE_TTL: Duration = Duration::from_secs(45);
const MAX_H1_PER_KEY: usize = 6;
const MAX_POOL_KEYS: usize = 64;

pub fn public_https(url: &Url) -> bool {
    url.port_or_known_default() == Some(443) && public_https_host(url)
}

/// 仅匿名外部图片可使用非特权 HTTPS 端口；DNS 和重定向仍须逐跳验证。
pub fn public_image_https(url: &Url) -> bool {
    matches!(url.port_or_known_default(), Some(443 | 1024..=65535)) && public_https_host(url)
}

fn public_https_host(url: &Url) -> bool {
    url.scheme() == "https"
        && url.username().is_empty()
        && url.password().is_none()
        && url.fragment().is_none()
        && matches!(url.host(),Some(url::Host::Domain(domain)) if domain.contains('.') && !domain.ends_with(".local") && !domain.ends_with(".localhost"))
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum HostScope {
    Declared,
    PluginHttp,
    PublicResource,
}

pub struct Transport {
    pub(crate) tls: Arc<ClientConfig>,
    pub(crate) proxy: Option<Url>,
    pool: Arc<Mutex<ConnectionPool>>,
}
#[derive(Clone)]
pub struct Request {
    pub url: Url,
    pub method: Method,
    pub headers: HeaderMap,
    pub body: Option<Bytes>,
    pub connect_address: Option<IpAddr>,
    pub follow_redirects: bool,
}
pub struct Response {
    pub status: StatusCode,
    pub headers: HeaderMap,
    pub body: Bytes,
    pub url: Url,
}

#[derive(Clone, Eq, PartialEq, Hash)]
struct PoolKey {
    // Hyper drives each connection on the runtime that spawned it. A plugin's
    // current-thread runtime stops polling when its invocation returns.
    runtime: tokio::runtime::Id,
    partition: u64,
    scheme: String,
    host: String,
    port: u16,
    pinned: Option<IpAddr>,
}

struct H1Entry {
    sender: hyper::client::conn::http1::SendRequest<Full<Bytes>>,
    task: Arc<ConnectionTask>,
    idle_since: Instant,
    epoch: CancellationToken,
}

struct H2Entry {
    sender: hyper::client::conn::http2::SendRequest<Full<Bytes>>,
    task: Arc<ConnectionTask>,
    last_used: Instant,
    epoch: CancellationToken,
}

#[derive(Default)]
struct ConnectionPool {
    h1: HashMap<PoolKey, Vec<H1Entry>>,
    h2: HashMap<PoolKey, H2Entry>,
}

enum PooledSender {
    H1 {
        sender: hyper::client::conn::http1::SendRequest<Full<Bytes>>,
        task: Arc<ConnectionTask>,
        reused: bool,
    },
    H2 {
        sender: hyper::client::conn::http2::SendRequest<Full<Bytes>>,
        task: Arc<ConnectionTask>,
        reused: bool,
    },
}

struct RecycleH1 {
    key: PoolKey,
    pool: Arc<Mutex<ConnectionPool>>,
    sender: hyper::client::conn::http1::SendRequest<Full<Bytes>>,
    task: Arc<ConnectionTask>,
    epoch: CancellationToken,
    keep_alive: bool,
}

impl ConnectionPool {
    fn prune_locked(&mut self) {
        let now = Instant::now();
        self.h2.retain(|_, entry| {
            !entry.epoch.is_cancelled()
                && !entry.sender.is_closed()
                && now.duration_since(entry.last_used) <= POOL_IDLE_TTL
        });
        self.h1.retain(|_, list| {
            list.retain(|entry| {
                !entry.epoch.is_cancelled()
                    && !entry.sender.is_closed()
                    && now.duration_since(entry.idle_since) <= POOL_IDLE_TTL
            });
            !list.is_empty()
        });
    }

    fn checkout(
        &mut self,
        key: &PoolKey,
        epoch: &CancellationToken,
        allow_h2: bool,
    ) -> Option<PooledSender> {
        self.prune_locked();
        if allow_h2 {
            if let Some(entry) = self.h2.get_mut(key) {
                if !epoch.is_cancelled() && !entry.sender.is_closed() {
                    entry.last_used = Instant::now();
                    return Some(PooledSender::H2 {
                        sender: entry.sender.clone(),
                        task: entry.task.clone(),
                        reused: true,
                    });
                }
            }
        }
        if let Some(list) = self.h1.get_mut(key) {
            while let Some(entry) = list.pop() {
                if !epoch.is_cancelled() && !entry.sender.is_closed() {
                    if list.is_empty() {
                        self.h1.remove(key);
                    }
                    return Some(PooledSender::H1 {
                        sender: entry.sender,
                        task: entry.task,
                        reused: true,
                    });
                }
            }
            self.h1.remove(key);
        }
        None
    }

    fn insert_h2(
        &mut self,
        key: PoolKey,
        sender: hyper::client::conn::http2::SendRequest<Full<Bytes>>,
        task: Arc<ConnectionTask>,
        epoch: CancellationToken,
    ) {
        self.prune_locked();
        if self.h2.len() >= MAX_POOL_KEYS {
            if let Some(oldest) = self
                .h2
                .iter()
                .min_by_key(|(_, e)| e.last_used)
                .map(|(k, _)| k.clone())
            {
                self.h2.remove(&oldest);
            }
        }
        self.h2.insert(
            key,
            H2Entry {
                sender,
                task,
                last_used: Instant::now(),
                epoch,
            },
        );
    }

    fn evict_h2(&mut self, key: &PoolKey) {
        self.h2.remove(key);
    }

    fn checkin_h1(&mut self, key: PoolKey, entry: H1Entry) {
        if entry.epoch.is_cancelled() || entry.sender.is_closed() {
            return;
        }
        self.prune_locked();
        if !self.h1.contains_key(&key) && self.h1.len() >= MAX_POOL_KEYS {
            if let Some(oldest) = self
                .h1
                .iter()
                .min_by_key(|(_, v)| v.last().map_or_else(Instant::now, |e| e.idle_since))
                .map(|(k, _)| k.clone())
            {
                self.h1.remove(&oldest);
            }
        }
        let list = self.h1.entry(key).or_default();
        if list.len() >= MAX_H1_PER_KEY {
            list.remove(0);
        }
        list.push(entry);
    }
}

// 只要请求结束或 future 被取消，负责套接字的后台任务就一起退出。
pub(crate) struct ConnectionTask(pub(crate) tokio::task::JoinHandle<()>);
impl Drop for ConnectionTask {
    fn drop(&mut self) {
        self.0.abort();
    }
}

/// 保持连接直到读取完成、调用取消或接收方释放句柄。数据面直接消费原始字节。
pub struct WireResponse {
    pub status: StatusCode,
    pub headers: HeaderMap,
    pub url: Url,
    body: hyper::body::Incoming,
    _connection: Arc<ConnectionTask>,
    recycle: Option<RecycleH1>,
    epoch: CancellationToken,
    cancel: CancellationToken,
    deadline: tokio::time::Instant,
}
impl WireResponse {
    pub fn idle_timeout(&mut self, timeout: Duration) {
        self.deadline = tokio::time::Instant::now() + timeout;
    }
    pub async fn next_chunk(&mut self) -> Result<Option<Bytes>, Error> {
        loop {
            let frame = tokio::select! {biased;_=self.cancel.cancelled()=>return Err(Error::Cancelled),_=self.epoch.cancelled()=>return Err(Error::Cancelled),
            result=tokio::time::timeout_at(self.deadline,self.body.frame())=>result.map_err(|_|Error::Timeout)?,};
            let Some(frame) = frame else {
                if let Some(r) = self.recycle.take() {
                    if r.keep_alive {
                        if let Ok(mut guard) = r.pool.lock() {
                            guard.checkin_h1(
                                r.key,
                                H1Entry {
                                    sender: r.sender,
                                    task: r.task,
                                    idle_since: Instant::now(),
                                    epoch: r.epoch,
                                },
                            );
                        }
                    }
                }
                return Ok(None);
            };
            if let Ok(bytes) = frame.map_err(|_| Error::Network)?.into_data() {
                return Ok(Some(bytes));
            }
        }
    }
}

impl Transport {
    pub fn new(proxy: Option<Url>, roots: RootCertStore) -> Result<Self, Error> {
        let tls = Self::tls_builder()?
            .with_root_certificates(roots)
            .with_no_client_auth();
        Self::configured(proxy, tls)
    }

    pub fn with_system_trust(proxy: Option<Url>, certs: Vec<Vec<u8>>) -> Result<Self, Error> {
        #[cfg(any(target_vendor = "apple", target_os = "linux"))]
        if certs.is_empty() {
            use rustls_platform_verifier::BuilderVerifierExt;
            let tls = Self::tls_builder()?
                .with_platform_verifier()
                .map_err(|_| Error::Tls)?
                .with_no_client_auth();
            return Self::configured(proxy, tls);
        }
        Self::new(proxy, Self::system_roots(certs)?)
    }

    fn tls_builder() -> Result<rustls::ConfigBuilder<ClientConfig, rustls::WantsVerifier>, Error> {
        ClientConfig::builder_with_provider(Arc::new(rustls::crypto::ring::default_provider()))
            .with_safe_default_protocol_versions()
            .map_err(|_| Error::Tls)
    }

    fn configured(proxy: Option<Url>, mut tls: ClientConfig) -> Result<Self, Error> {
        if proxy.as_ref().is_some_and(|p| {
            !matches!(p.scheme(), "http" | "https")
                || p.host().is_none()
                || p.path() != "/"
                || p.port() == Some(0)
                || crate::connect::proxy_authorization(p).is_err()
                || p.query().is_some()
                || p.fragment().is_some()
        }) {
            return Err(Error::Blocked);
        }
        tls.alpn_protocols = vec![b"h2".to_vec(), b"http/1.1".to_vec()];
        Ok(Self {
            proxy,
            tls: Arc::new(tls),
            pool: Arc::new(Mutex::new(ConnectionPool::default())),
        })
    }

    fn tls_for(&self, purpose: Purpose) -> Arc<ClientConfig> {
        if purpose == Purpose::Translation {
            crate::connect::http1_tls_config(&self.tls)
        } else {
            self.tls.clone()
        }
    }
    pub fn public_roots() -> RootCertStore {
        RootCertStore::from_iter(webpki_roots::TLS_SERVER_ROOTS.iter().cloned())
    }
    fn system_roots(certs: Vec<Vec<u8>>) -> Result<RootCertStore, Error> {
        let mut roots = RootCertStore::empty();
        let (accepted, _) = roots.add_parsable_certificates(
            certs
                .into_iter()
                .map(rustls::pki_types::CertificateDer::from),
        );
        if accepted == 0 {
            return Err(Error::Tls);
        }
        Ok(roots)
    }
    pub async fn execute(
        &self,
        session: &Session,
        domains: &[String],
        request: Request,
        max_bytes: usize,
        timeout: Duration,
        cancel: &CancellationToken,
    ) -> Result<Response, Error> {
        let scope = if session.purpose() == crate::Purpose::ExternalImage {
            HostScope::PublicResource
        } else {
            HostScope::Declared
        };
        self.buffered(
            session, domains, request, max_bytes, timeout, cancel, None, scope, false,
        )
        .await
    }
    pub async fn execute_plugin(
        &self,
        session: &Session,
        domains: &[String],
        request: Request,
        max_bytes: usize,
        timeout: Duration,
        cancel: &CancellationToken,
        read: Option<&crate::ReadScope>,
    ) -> Result<Response, Error> {
        self.execute_plugin_query(
            session, domains, request, max_bytes, timeout, cancel, read, false,
        )
        .await
    }
    pub async fn execute_plugin_query(
        &self,
        session: &Session,
        domains: &[String],
        request: Request,
        max_bytes: usize,
        timeout: Duration,
        cancel: &CancellationToken,
        read: Option<&crate::ReadScope>,
        read_only_text: bool,
    ) -> Result<Response, Error> {
        if session.purpose() != crate::Purpose::Source {
            return Err(Error::Blocked);
        }
        self.buffered(
            session,
            domains,
            request,
            max_bytes,
            timeout,
            cancel,
            read,
            HostScope::PluginHttp,
            read_only_text,
        )
        .await
    }
    async fn buffered(
        &self,
        session: &Session,
        domains: &[String],
        request: Request,
        max_bytes: usize,
        timeout: Duration,
        cancel: &CancellationToken,
        read: Option<&crate::ReadScope>,
        scope: HostScope,
        read_only_text: bool,
    ) -> Result<Response, Error> {
        let head = request.method == Method::HEAD;
        let idempotent = (matches!(request.method, Method::GET | Method::HEAD)
            && request.body.is_none())
            || (read_only_text && request.method == Method::POST && request.body.is_some());
        let resume_query =
            request.method == Method::POST && read.is_some_and(|scope| scope.is_replay());
        let max_attempts = if idempotent && !resume_query { 3 } else { 1 };
        let overall_deadline = tokio::time::Instant::now() + timeout;
        let mut last_err = Error::Network;

        for attempt in 0..max_attempts {
            if cancel.is_cancelled() {
                return Err(Error::Cancelled);
            }
            if attempt > 0 {
                let backoff = Duration::from_millis(150 * attempt as u64);
                let now = tokio::time::Instant::now();
                if now + backoff + Duration::from_millis(800) >= overall_deadline {
                    return Err(last_err);
                }
                tokio::select! {
                    biased;
                    _ = cancel.cancelled() => return Err(Error::Cancelled),
                    _ = tokio::time::sleep(backoff) => {}
                }
            }
            let remaining = overall_deadline.saturating_duration_since(tokio::time::Instant::now());
            if remaining.is_zero() {
                return Err(Error::Timeout);
            }
            let step = async {
                let mut response = self
                    .open_scoped(
                        session,
                        domains,
                        request.clone(),
                        remaining,
                        cancel,
                        scope,
                        read.map(|s| (s, read_only_text)),
                    )
                    .await?;
                let mut data = Vec::new();
                while let Some(chunk) = response.next_chunk().await? {
                    if chunk.len() > max_bytes - data.len() {
                        return Err(Error::Limit);
                    }
                    data.extend_from_slice(&chunk);
                }
                if !head && !data.is_empty() {
                    if let Some(encoding) = response.headers.get(header::CONTENT_ENCODING) {
                        data = decode(
                            data,
                            encoding.to_str().map_err(|_| Error::Network)?,
                            max_bytes,
                        )?;
                    }
                }
                Ok(Response {
                    status: response.status,
                    headers: response.headers,
                    body: data.into(),
                    url: response.url,
                })
            };
            match step.await {
                Ok(resp) => {
                    if idempotent
                        && attempt + 1 < max_attempts
                        && matches!(resp.status.as_u16(), 408 | 500 | 502 | 503 | 504)
                        && !resp
                            .headers
                            .get("cf-mitigated")
                            .is_some_and(|v| v == "challenge")
                        && tokio::time::Instant::now()
                            + Duration::from_millis(800 + 150 * (attempt + 1) as u64)
                            < overall_deadline
                    {
                        last_err = Error::Network;
                        continue;
                    }
                    return Ok(resp);
                }
                Err(err @ (Error::Network | Error::Connection | Error::Timeout))
                    if idempotent && attempt + 1 < max_attempts =>
                {
                    last_err = err;
                    continue;
                }
                Err(err) => return Err(err),
            }
        }
        Err(last_err)
    }
    pub async fn open(
        &self,
        session: &Session,
        domains: &[String],
        request: Request,
        timeout: Duration,
        cancel: &CancellationToken,
    ) -> Result<WireResponse, Error> {
        self.open_scoped(
            session,
            domains,
            request,
            timeout,
            cancel,
            HostScope::Declared,
            None,
        )
        .await
    }
    pub async fn open_media(
        &self,
        session: &Session,
        domains: &[String],
        request: Request,
        timeout: Duration,
        cancel: &CancellationToken,
        session_scope: bool,
    ) -> Result<WireResponse, Error> {
        if session.purpose() != crate::Purpose::Media {
            return Err(Error::Blocked);
        }
        let scope = if session_scope {
            HostScope::PublicResource
        } else {
            HostScope::Declared
        };
        self.open_scoped(session, domains, request, timeout, cancel, scope, None)
            .await
    }
    async fn open_scoped(
        &self,
        session: &Session,
        domains: &[String],
        request: Request,
        timeout: Duration,
        cancel: &CancellationToken,
        scope: HostScope,
        read: Option<(&crate::ReadScope, bool)>,
    ) -> Result<WireResponse, Error> {
        let epoch = session.token()?;
        let deadline = tokio::time::Instant::now() + timeout;
        tokio::select! {biased;
            _=cancel.cancelled()=>Err(Error::Cancelled),_=epoch.cancelled()=>Err(Error::Cancelled),
            result=tokio::time::timeout_at(deadline,self.transfer(session,domains,request,&epoch,cancel,deadline,scope,read))=>result.map_err(|_|Error::Timeout)?,
        }
    }
    async fn transfer(
        &self,
        session: &Session,
        domains: &[String],
        mut request: Request,
        epoch: &CancellationToken,
        cancel: &CancellationToken,
        deadline: tokio::time::Instant,
        scope: HostScope,
        read: Option<(&crate::ReadScope, bool)>,
    ) -> Result<WireResponse, Error> {
        let allow_h2 = session.purpose() != Purpose::Translation;
        let tls = self.tls_for(session.purpose());
        let original = request.url.origin();
        let mut original_chain = true;
        if scope == HostScope::PublicResource
            && (!matches!(request.method, Method::GET | Method::HEAD)
                || request.body.is_some()
                || request.connect_address.is_some())
        {
            return Err(Error::Blocked);
        }
        if request.connect_address.is_some_and(|ip| {
            !ip.is_ipv4()
                || !public_address(ip)
                || matches!(ip,IpAddr::V4(v) if matches!(v.octets(),[198,18|19,_,_]))
        }) || request.connect_address.is_some()
            && (!public_https(&request.url) || authorize(&request.url, domains).is_err())
        {
            return Err(Error::Blocked);
        }
        if !matches!(
            request.method,
            Method::GET
                | Method::HEAD
                | Method::POST
                | Method::PUT
                | Method::PATCH
                | Method::DELETE
                | Method::OPTIONS
        ) {
            return Err(Error::Blocked);
        }
        for name in [
            header::HOST,
            header::CONTENT_LENGTH,
            header::TRANSFER_ENCODING,
            header::CONNECTION,
            header::UPGRADE,
            header::PROXY_AUTHORIZATION,
            header::ACCEPT_ENCODING,
            header::TRAILER,
            header::TE,
        ] {
            request.headers.remove(name);
        }
        if !session.purpose.credentials() {
            request.headers.remove(header::COOKIE);
            request.headers.remove(header::AUTHORIZATION);
        }
        for _ in 0..8 {
            if let Some((scope, read_only)) = read {
                if read_only && request.method == Method::POST && request.body.is_some() {
                    scope.record_query(
                        &request.url,
                        request.body.as_deref().unwrap_or_default(),
                        epoch,
                    )?;
                } else {
                    scope.hop(&request, epoch)?;
                }
            }
            let url = &request.url;
            // Android's network-security-config does not govern native Rust sockets.
            // Site credentials and plugin-controlled requests must always use TLS.
            if session.purpose() == crate::Purpose::Source
                && (url.scheme() != "https"
                    || (scope == HostScope::PluginHttp && !public_https(url)))
            {
                return Err(Error::Blocked);
            }
            let target_allowed = match session.purpose() {
                crate::Purpose::ExternalImage => public_image_https(url),
                crate::Purpose::Media => public_https(url),
                _ => true,
            };
            if !target_allowed {
                return Err(Error::Blocked);
            }
            let declared = authorize(url, domains).is_ok();
            let external_read = scope == HostScope::PluginHttp && !declared;
            if external_read {
                // 普通插件可读取公开外域资源。站点 Cookie、任意自定义凭据和连接地址不能外借。
                if !public_https(url)
                    || !matches!(request.method, Method::GET | Method::HEAD)
                    || request.body.is_some()
                    || (url.origin() == original && request.connect_address.is_some())
                {
                    return Err(Error::Blocked);
                }
                crate::policy::strip_cross_origin(&mut request.headers);
            } else if scope == HostScope::Declared && !declared {
                return Err(Error::Blocked);
            }
            let pinned = if url.origin() == original {
                request.connect_address
            } else {
                None
            };
            let addresses = AddressPolicy::AllPublic;
            let mut outbound_headers = request.headers.clone();
            if original_chain && declared && public_https(url) {
                if scope == HostScope::PluginHttp {
                    outbound_headers.extend(session.request_headers.clone());
                    if !outbound_headers.contains_key(header::USER_AGENT) {
                        if let Some(agent) = session.verified_agent(url)? {
                            outbound_headers.insert(header::USER_AGENT, agent);
                        }
                    }
                } else if scope == HostScope::PublicResource
                    && matches!(
                        session.purpose(),
                        crate::Purpose::ExternalImage | crate::Purpose::Media
                    )
                    && !outbound_headers.contains_key(header::USER_AGENT)
                {
                    if let Some(agent) = session.user_agent.clone().or(session.verified_agent(url)?)
                    {
                        outbound_headers.insert(header::USER_AGENT, agent);
                    }
                }
            }
            if !outbound_headers.contains_key(header::USER_AGENT) {
                outbound_headers.insert(
                    header::USER_AGENT,
                    header::HeaderValue::from_static(DEFAULT_USER_AGENT),
                );
            }
            if !external_read && !outbound_headers.contains_key(header::COOKIE) {
                let value = session.header(url, epoch)?;
                if !value.is_empty() {
                    outbound_headers
                        .insert(header::COOKIE, value.parse().map_err(|_| Error::Blocked)?);
                }
            }
            outbound_headers.insert(
                header::ACCEPT_ENCODING,
                if !session.purpose.credentials() || outbound_headers.contains_key(header::RANGE) {
                    header::HeaderValue::from_static("identity")
                } else {
                    header::HeaderValue::from_static("gzip, deflate")
                },
            );

            let host_str = url.host_str().ok_or(Error::Blocked)?.to_owned();
            let port = url.port_or_known_default().ok_or(Error::Blocked)?;
            let pool_key = PoolKey {
                runtime: tokio::runtime::Handle::current().id(),
                partition: session.id,
                scheme: url.scheme().to_owned(),
                host: host_str,
                port,
                pinned,
            };

            let build_req = |is_h2: bool| -> Result<http::Request<Full<Bytes>>, Error> {
                let mut clean_h2 = url.clone();
                clean_h2.set_fragment(None);
                let uri = if is_h2 {
                    clean_h2.as_str()
                } else {
                    &url[Position::BeforePath..Position::AfterQuery]
                };
                let mut builder = http::Request::builder().method(&request.method).uri(uri);
                let headers = builder.headers_mut().ok_or(Error::Blocked)?;
                headers.clone_from(&outbound_headers);
                if is_h2 {
                    for hop in [
                        header::HOST,
                        header::CONNECTION,
                        header::HeaderName::from_static("keep-alive"),
                        header::HeaderName::from_static("proxy-connection"),
                        header::TRANSFER_ENCODING,
                        header::UPGRADE,
                    ] {
                        headers.remove(hop);
                    }
                } else {
                    let authority = &url[Position::BeforeHost..Position::AfterPort];
                    headers.insert(header::HOST, authority.parse().map_err(|_| Error::Blocked)?);
                }
                builder
                    .body(Full::new(request.body.clone().unwrap_or_default()))
                    .map_err(|_| Error::Blocked)
            };

            let (response, task, recycled_h1) = {
                let mut pooled = self
                    .pool
                    .lock()
                    .ok()
                    .and_then(|mut guard| guard.checkout(&pool_key, epoch, allow_h2));
                let mut outcome = None;
                for _ in 0..2 {
                    let sender_choice = match pooled.take() {
                        Some(s) => s,
                        None => {
                            let (socket, is_h2) =
                                connect(url, pinned, self.proxy.as_ref(), tls.clone(), addresses)
                                    .await?;
                            if is_h2 {
                                let (sender, connection) =
                                    hyper::client::conn::http2::Builder::new(TokioExecutor::new())
                                        .handshake(TokioIo::new(socket))
                                        .await
                                        .map_err(|_| Error::Network)?;
                                let task = Arc::new(ConnectionTask(tokio::spawn(async move {
                                    let _ = connection.await;
                                })));
                                if let Ok(mut guard) = self.pool.lock() {
                                    guard.insert_h2(
                                        pool_key.clone(),
                                        sender.clone(),
                                        task.clone(),
                                        epoch.clone(),
                                    );
                                }
                                PooledSender::H2 {
                                    sender,
                                    task,
                                    reused: false,
                                }
                            } else {
                                let (sender, connection) =
                                    hyper::client::conn::http1::handshake(TokioIo::new(socket))
                                        .await
                                        .map_err(|_| Error::Network)?;
                                let task = Arc::new(ConnectionTask(tokio::spawn(async move {
                                    let _ = connection.await;
                                })));
                                PooledSender::H1 {
                                    sender,
                                    task,
                                    reused: false,
                                }
                            }
                        }
                    };
                    match sender_choice {
                        PooledSender::H2 {
                            mut sender,
                            task,
                            reused,
                        } => {
                            let req = build_req(true)?;
                            let sent = match sender.ready().await {
                                Ok(()) => sender.send_request(req).await,
                                Err(e) => Err(e),
                            };
                            match sent {
                                Ok(resp) => {
                                    outcome = Some((resp, task, None));
                                    break;
                                }
                                Err(_) if reused => {
                                    if let Ok(mut guard) = self.pool.lock() {
                                        guard.evict_h2(&pool_key);
                                    }
                                    continue;
                                }
                                Err(_) => {
                                    if let Ok(mut guard) = self.pool.lock() {
                                        guard.evict_h2(&pool_key);
                                    }
                                    return Err(Error::Network);
                                }
                            }
                        }
                        PooledSender::H1 {
                            mut sender,
                            task,
                            reused,
                        } => {
                            let req = build_req(false)?;
                            let sent = match sender.ready().await {
                                Ok(()) => sender.send_request(req).await,
                                Err(e) => Err(e),
                            };
                            match sent {
                                Ok(resp) => {
                                    let ver = resp.version();
                                    let close = ver == http::Version::HTTP_10
                                        || resp.headers().get_all(header::CONNECTION).iter().any(
                                            |v| {
                                                v.to_str().ok().is_some_and(|s| {
                                                    s.to_ascii_lowercase()
                                                        .split(',')
                                                        .any(|t| t.trim() == "close")
                                                })
                                            },
                                        );
                                    outcome = Some((
                                        resp,
                                        task.clone(),
                                        Some(RecycleH1 {
                                            key: pool_key.clone(),
                                            pool: self.pool.clone(),
                                            sender,
                                            task,
                                            epoch: epoch.clone(),
                                            keep_alive: !close,
                                        }),
                                    ));
                                    break;
                                }
                                Err(_) if reused => continue,
                                Err(_) => return Err(Error::Network),
                            }
                        }
                    }
                }
                outcome.ok_or(Error::Network)?
            };
            let status = response.status();
            if !external_read {
                session.accept(url, response.headers(), epoch)?;
            }
            if request.follow_redirects && matches!(status.as_u16(), 301 | 302 | 303 | 307 | 308) {
                if let Some(location) = response.headers().get(header::LOCATION) {
                    let next = url
                        .join(location.to_str().map_err(|_| Error::Blocked)?)
                        .map_err(|_| Error::Blocked)?;
                    original_chain &= url.origin() == next.origin();
                    redirect(
                        url,
                        &next,
                        status,
                        &mut request.method,
                        &mut request.headers,
                        &mut request.body,
                    )?;
                    request.url = next;
                    continue;
                }
            }
            let (parts, body) = response.into_parts();
            return Ok(WireResponse {
                status,
                headers: parts.headers,
                url: request.url,
                body,
                _connection: task,
                recycle: recycled_h1,
                epoch: epoch.clone(),
                cancel: cancel.clone(),
                deadline,
            });
        }
        Err(Error::Blocked)
    }
}

fn decode(mut bytes: Vec<u8>, encodings: &str, limit: usize) -> Result<Vec<u8>, Error> {
    use std::io::Read;
    for label in encodings.split(',').rev() {
        let reader: Box<dyn Read> = match label.trim().to_ascii_lowercase().as_str() {
            "identity" => continue,
            "gzip" => Box::new(flate2::read::MultiGzDecoder::new(bytes.as_slice())),
            "deflate" => Box::new(flate2::read::ZlibDecoder::new(bytes.as_slice())),
            _ => return Err(Error::Network),
        };
        let mut decoded = Vec::new();
        reader
            .take((limit as u64).saturating_add(1))
            .read_to_end(&mut decoded)
            .map_err(|_| Error::Network)?;
        if decoded.len() > limit {
            return Err(Error::Limit);
        }
        bytes = decoded;
    }
    Ok(bytes)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{Purpose, Sessions};

    #[test]
    fn transport_configures_http2_alpn_and_http1_helper_uses_http1() {
        let t = Transport::new(None, Transport::public_roots()).expect("transport");
        assert_eq!(
            t.tls.alpn_protocols,
            vec![b"h2".to_vec(), b"http/1.1".to_vec()]
        );
        let h1 = crate::connect::http1_tls_config(&t.tls);
        assert_eq!(h1.alpn_protocols, vec![b"http/1.1".to_vec()]);
        assert_eq!(
            t.tls_for(Purpose::Translation).alpn_protocols,
            vec![b"http/1.1".to_vec()]
        );
        assert_eq!(
            t.tls_for(Purpose::Source).alpn_protocols,
            vec![b"h2".to_vec(), b"http/1.1".to_vec()]
        );
    }

    #[test]
    fn sessions_isolate_ids_and_track_external_image_user_agent() {
        let dir = tempfile::tempdir().unwrap();
        let sessions = Sessions::new(dir.path());
        let a = sessions
            .partition("site_a", Purpose::ExternalImage)
            .unwrap();
        let b = sessions
            .partition("site_b", Purpose::ExternalImage)
            .unwrap();
        assert_ne!(a.id, b.id);
        let custom = a.with_user_agent(http::HeaderValue::from_static("CustomUA/1.0"));
        assert_eq!(custom.user_agent.as_ref().unwrap(), "CustomUA/1.0");
    }

    #[tokio::test]
    async fn connection_pool_isolates_partitions_and_invalidates_cancelled_epoch() {
        let (a, _b) = tokio::io::duplex(64);
        let (sender1, conn1) = hyper::client::conn::http1::handshake(TokioIo::new(a))
            .await
            .unwrap();
        let task1 = Arc::new(ConnectionTask(tokio::spawn(async move {
            let _ = conn1.await;
        })));
        let epoch1 = CancellationToken::new();
        let key1 = PoolKey {
            runtime: tokio::runtime::Handle::current().id(),
            partition: 1,
            scheme: "https".to_owned(),
            host: "example.com".to_owned(),
            port: 443,
            pinned: None,
        };
        let key2 = PoolKey {
            partition: 2,
            ..key1.clone()
        };
        let mut pool = ConnectionPool::default();
        pool.checkin_h1(
            key1.clone(),
            H1Entry {
                sender: sender1,
                task: task1,
                idle_since: Instant::now(),
                epoch: epoch1.clone(),
            },
        );
        assert!(pool.checkout(&key2, &epoch1, true).is_none());
        let other_runtime = std::thread::spawn(|| {
            tokio::runtime::Builder::new_current_thread()
                .build()
                .unwrap()
                .handle()
                .id()
        })
        .join()
        .unwrap();
        assert!(pool
            .checkout(
                &PoolKey {
                    runtime: other_runtime,
                    ..key1.clone()
                },
                &epoch1,
                true,
            )
            .is_none());
        let checked = pool.checkout(&key1, &epoch1, true);
        assert!(matches!(
            checked,
            Some(PooledSender::H1 { reused: true, .. })
        ));

        let (a2, _b2) = tokio::io::duplex(64);
        let (sender2, conn2) = hyper::client::conn::http1::handshake(TokioIo::new(a2))
            .await
            .unwrap();
        let task2 = Arc::new(ConnectionTask(tokio::spawn(async move {
            let _ = conn2.await;
        })));
        pool.checkin_h1(
            key1.clone(),
            H1Entry {
                sender: sender2,
                task: task2,
                idle_since: Instant::now(),
                epoch: epoch1.clone(),
            },
        );
        epoch1.cancel();
        assert!(pool.checkout(&key1, &epoch1, true).is_none());
    }
}
