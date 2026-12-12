package main

import (
	"bytes"
	"context"
	"net"
	"net/http"
	"net/http/httptest"
	"testing"
	"time"
)

func TestHandleChat_ProxyBuildFailure_SetsProxyFailureHeader(t *testing.T) {
	upstream, _ := captureUpstream(t, http.StatusOK, "data: [DONE]\n\n", nil)
	req := httptest.NewRequest(http.MethodPost, "/v1/chat/completions", bytes.NewReader([]byte("{}")))
	req.Header.Set("X-Proxy-Url", "http://[::1")

	resp, _ := runSidecar(t, upstream, req)

	if resp.StatusCode != http.StatusBadGateway {
		t.Fatalf("status = %d, want 502", resp.StatusCode)
	}
	if got := resp.Header.Get("X-Proxy-Failure"); got != "connect" {
		t.Fatalf("X-Proxy-Failure = %q, want connect", got)
	}
}

func TestHandleChat_ProxyDialFailure_SetsProxyFailureHeader(t *testing.T) {
	upstream, _ := captureUpstream(t, http.StatusOK, "data: [DONE]\n\n", nil)
	req := httptest.NewRequest(http.MethodPost, "/v1/chat/completions", bytes.NewReader([]byte("{}")))
	req.Header.Set("X-Proxy-Url", "http://127.0.0.1:1")

	resp, _ := runSidecar(t, upstream, req)

	if resp.StatusCode != http.StatusBadGateway {
		t.Fatalf("status = %d, want 502", resp.StatusCode)
	}
	if got := resp.Header.Get("X-Proxy-Failure"); got != "connect" {
		t.Fatalf("X-Proxy-Failure = %q, want connect", got)
	}
}

func TestHandleChat_DirectUpstreamFailure_DoesNotSetProxyFailureHeader(t *testing.T) {
	upstream, _ := captureUpstream(t, http.StatusOK, "data: [DONE]\n\n", nil)
	upstream.Close()
	req := httptest.NewRequest(http.MethodPost, "/v1/chat/completions", bytes.NewReader([]byte("{}")))

	resp, _ := runSidecar(t, upstream, req)

	if resp.StatusCode != http.StatusBadGateway {
		t.Fatalf("status = %d, want 502", resp.StatusCode)
	}
	if got := resp.Header.Get("X-Proxy-Failure"); got != "" {
		t.Fatalf("direct upstream error must not mark proxy failure, got %q", got)
	}
}

func TestBuildTransport_DisablesIdleConnectionReuse(t *testing.T) {
	transport, err := buildTransport("")
	if err != nil {
		t.Fatalf("buildTransport: %v", err)
	}
	if !transport.DisableKeepAlives {
		t.Fatal("per-request transports must not retain idle keep-alive connections")
	}
}

func TestBuildTransport_Socks5DialHonorsCancellation(t *testing.T) {
	listener, err := net.Listen("tcp", "127.0.0.1:0")
	if err != nil {
		t.Fatalf("listen: %v", err)
	}
	defer listener.Close()
	acceptedDone := make(chan struct{})
	defer close(acceptedDone)
	go func() {
		conn, acceptErr := listener.Accept()
		if acceptErr == nil {
			defer conn.Close()
			<-acceptedDone // giữ connection mở nhưng không trả SOCKS handshake
		}
	}()
	transport, err := buildTransport("socks5://" + listener.Addr().String())
	if err != nil {
		t.Fatalf("buildTransport: %v", err)
	}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	done := make(chan error, 1)
	go func() {
		_, dialErr := transport.DialContext(ctx, "tcp", "example.com:80")
		done <- dialErr
	}()
	time.Sleep(50 * time.Millisecond)
	cancel()

	select {
	case dialErr := <-done:
		if dialErr == nil {
			t.Fatal("cancelled SOCKS5 dial unexpectedly succeeded")
		}
	case <-time.After(2 * time.Second):
		t.Fatal("SOCKS5 dial ignored cancellation during handshake")
	}
}

func TestHandleChat_BodyOver32MiB_Returns413WithoutCallingUpstream(t *testing.T) {
	upstream, capture := captureUpstream(t, http.StatusOK, "data: [DONE]\n\n", nil)
	body := bytes.Repeat([]byte("x"), 32<<20+1)
	req := httptest.NewRequest(http.MethodPost, "/v1/chat/completions", bytes.NewReader(body))
	req.Header.Set("Authorization", "Bearer sk-real")

	resp, _ := runSidecar(t, upstream, req)

	if resp.StatusCode != http.StatusRequestEntityTooLarge {
		t.Fatalf("status = %d, want 413", resp.StatusCode)
	}
	if capture.method != "" {
		t.Fatalf("oversized body reached upstream with method %q", capture.method)
	}
}

func TestHandleChat_BodyAt32MiB_PassesThrough(t *testing.T) {
	upstream, capture := captureUpstream(t, http.StatusOK, "data: [DONE]\n\n", nil)
	body := bytes.Repeat([]byte("x"), 32<<20)
	req := httptest.NewRequest(http.MethodPost, "/v1/chat/completions", bytes.NewReader(body))
	req.Header.Set("Authorization", "Bearer sk-real")

	resp, _ := runSidecar(t, upstream, req)

	if resp.StatusCode != http.StatusOK {
		t.Fatalf("status = %d, want 200", resp.StatusCode)
	}
	if len(capture.body) != 32<<20 {
		t.Fatalf("upstream body length = %d, want %d", len(capture.body), 32<<20)
	}
}
