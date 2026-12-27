use std::{
    io::{self, BufRead, BufReader, Read, Write},
    net::{Shutdown, TcpListener, TcpStream, ToSocketAddrs},
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    },
    thread::{self, JoinHandle},
    time::Duration,
};

use url::Url;

use crate::workspace::Result;

const IO_TIMEOUT: Duration = Duration::from_secs(25);
const MAX_PROXY_CONNECTIONS: usize = 8;

/// Keeps SVN's credential-bearing HTTPS session inside the saved authority.
/// The client and server own TLS, including normal certificate validation.
pub(crate) struct SvnTunnel {
    port: u16,
    stop: Arc<AtomicBool>,
    listener: Option<JoinHandle<()>>,
}

impl SvnTunnel {
    pub(crate) fn start(origin: &Url) -> Result<Self> {
        let host = origin.host_str().ok_or("Missing SVN account host")?;
        let port = origin
            .port_or_known_default()
            .ok_or("Missing SVN account port")?;
        let authority = Arc::new(format!("{host}:{port}"));
        let listener = TcpListener::bind((std::net::Ipv4Addr::LOCALHOST, 0))
            .map_err(|_| "Cannot constrain the SVN HTTPS connection")?;
        listener
            .set_nonblocking(true)
            .map_err(|_| "Cannot open the SVN tunnel")?;
        let local_port = listener
            .local_addr()
            .map_err(|_| "Cannot open the SVN tunnel")?
            .port();
        let stop = Arc::new(AtomicBool::new(false));
        let stop_listener = Arc::clone(&stop);
        let worker = thread::spawn(move || {
            let mut guests: Vec<JoinHandle<io::Result<()>>> = Vec::new();
            while !stop_listener.load(Ordering::Acquire) {
                guests.retain(|guest| !guest.is_finished());
                match listener.accept() {
                    Ok((client, _)) if guests.len() < MAX_PROXY_CONNECTIONS => {
                        let authority = Arc::clone(&authority);
                        guests.push(thread::spawn(move || tunnel(client, &authority)));
                    }
                    Ok(_) => {}
                    Err(error) if error.kind() == io::ErrorKind::WouldBlock => {
                        thread::sleep(Duration::from_millis(5))
                    }
                    Err(_) => break,
                }
            }
        });
        Ok(Self {
            port: local_port,
            stop,
            listener: Some(worker),
        })
    }

    pub(crate) fn port(&self) -> u16 {
        self.port
    }
}

impl Drop for SvnTunnel {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Release);
        if let Some(listener) = self.listener.take() {
            let _ = listener.join();
        }
    }
}

fn tunnel(mut client: TcpStream, authority: &str) -> io::Result<()> {
    client.set_read_timeout(Some(IO_TIMEOUT))?;
    client.set_write_timeout(Some(IO_TIMEOUT))?;
    let mut headers = BufReader::new((&client).take(8192));
    let mut line = Vec::new();
    headers.read_until(b'\n', &mut line)?;
    let connect = std::str::from_utf8(&line).ok().is_some_and(|line| {
        let fields = line.trim_end_matches(['\r', '\n']).split_ascii_whitespace().collect::<Vec<_>>();
        matches!(fields.as_slice(), ["CONNECT", host, "HTTP/1.0" | "HTTP/1.1"] if host.eq_ignore_ascii_case(authority))
    });
    if !connect {
        return client.write_all(
            b"HTTP/1.1 403 Forbidden\r\nConnection: close\r\nContent-Length: 0\r\n\r\n",
        );
    }
    loop {
        line.clear();
        if headers.read_until(b'\n', &mut line)? == 0 {
            return Err(io::Error::new(
                io::ErrorKind::InvalidData,
                "Incomplete CONNECT headers",
            ));
        }
        if line == b"\r\n" {
            break;
        }
    }
    drop(headers);
    let mut upstream = authority
        .to_socket_addrs()?
        .take(4)
        .find_map(|address| TcpStream::connect_timeout(&address, Duration::from_secs(4)).ok())
        .ok_or_else(|| {
            io::Error::new(
                io::ErrorKind::NotConnected,
                "SVN HTTPS server is unavailable",
            )
        })?;
    upstream.set_read_timeout(Some(IO_TIMEOUT))?;
    upstream.set_write_timeout(Some(IO_TIMEOUT))?;
    client.write_all(b"HTTP/1.1 200 Connection Established\r\n\r\n")?;
    let mut inbound = client.try_clone()?;
    let mut outbound = upstream.try_clone()?;
    thread::scope(|scope| {
        scope.spawn(move || {
            let _ = io::copy(&mut inbound, &mut outbound);
            let _ = outbound.shutdown(Shutdown::Write);
        });
        let result = io::copy(&mut upstream, &mut client);
        let _ = client.shutdown(Shutdown::Both);
        result.map(|_| ())
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn svn_tunnel_only_forwards_the_configured_authority() {
        let target = TcpListener::bind("127.0.0.1:0").unwrap();
        let address = target.local_addr().unwrap();
        let tunnel = SvnTunnel::start(&Url::parse(&format!("https://{address}")).unwrap()).unwrap();
        let connect = || {
            let stream =
                TcpStream::connect((std::net::Ipv4Addr::LOCALHOST, tunnel.port())).unwrap();
            stream
                .set_read_timeout(Some(Duration::from_secs(2)))
                .unwrap();
            BufReader::new(stream)
        };
        let mut rejected = connect();
        rejected
            .get_mut()
            .write_all(b"CONNECT unapproved.invalid:443 HTTP/1.1\r\n\r\n")
            .unwrap();
        let mut reply = String::new();
        rejected.read_line(&mut reply).unwrap();
        assert_eq!(reply, "HTTP/1.1 403 Forbidden\r\n");

        let mut accepted = connect();
        write!(accepted.get_mut(), "CONNECT {address} HTTP/1.1\r\n\r\n").unwrap();
        let (mut upstream, _) = target.accept().unwrap();
        reply.clear();
        accepted.read_line(&mut reply).unwrap();
        assert_eq!(reply, "HTTP/1.1 200 Connection Established\r\n");
        reply.clear();
        accepted.read_line(&mut reply).unwrap();
        upstream.write_all(b"fixture").unwrap();
        let mut bytes = [0; 7];
        accepted.read_exact(&mut bytes).unwrap();
        assert_eq!(&bytes, b"fixture");
    }
}
