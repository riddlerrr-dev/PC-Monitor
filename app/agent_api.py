"""The agent's API, served only on the HTTPS agent port (docs/decisions/0002-agent-api.md).

A separate app from the dashboard. It has no session middleware, so a browser's cookie means nothing here, and it
needs no CSRF header, because nothing here uses cookies. Agents authenticate only with `Authorization: Bearer`.
"""

from __future__ import annotations

from typing import Annotated, Any, Literal

from fastapi import APIRouter, Depends, FastAPI, HTTPException, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse
from pydantic import AwareDatetime, BaseModel, Field
from starlette.types import ASGIApp, Message, Receive, Scope, Send

from .agents import AgentError, AgentHub, Reported
from .db import Row

MAX_BODY = 64 * 1024
MAX_EVENTS = 100
PREFIX = "/agent/v1"


class BodyLimit:
    """Refuses a request body over `limit` bytes with 413, whether or not it says how long it is: a chunked body
    is counted as it arrives. The body is read here and handed on to the app afterwards."""

    def __init__(self, app: ASGIApp, limit: int = MAX_BODY) -> None:
        self.app, self.limit = app, limit

    async def __call__(self, scope: Scope, receive: Receive, send: Send) -> None:
        if scope["type"] != "http":
            await self.app(scope, receive, send)
            return
        length = dict(scope["headers"]).get(b"content-length")
        if length is not None and (not length.isdigit() or int(length) > self.limit):
            await self._refuse(scope, receive, send)
            return
        chunks, size, more = [], 0, True
        while more:
            message = await receive()
            if message["type"] == "http.disconnect":
                return
            body = message.get("body", b"")
            size += len(body)
            if size > self.limit:
                await self._refuse(scope, receive, send)
                return
            chunks.append(body)
            more = message.get("more_body", False)
        replayed = False

        async def replay() -> Message:
            nonlocal replayed
            if not replayed:
                replayed = True
                return {"type": "http.request", "body": b"".join(chunks), "more_body": False}
            return await receive()  # after the body, only a disconnect can come

        await self.app(scope, replay, send)

    @staticmethod
    async def _refuse(scope: Scope, receive: Receive, send: Send) -> None:
        await JSONResponse({"detail": "Request too large"}, status_code=413)(scope, receive, send)


async def invalid(_: Request, exc: Exception) -> JSONResponse:
    """Say which fields were wrong, never what was sent: a mistyped code or a token must not come back."""
    errors = exc.errors() if isinstance(exc, RequestValidationError) else []
    return JSONResponse(
        {"detail": [{"loc": list(e.get("loc", ())), "msg": e.get("msg", "Invalid")} for e in errors]}, status_code=422
    )


class PairIn(BaseModel):
    code: str = Field(min_length=1, max_length=16)


class CheckinIn(BaseModel):
    version: str = Field(pattern=r"^[0-9A-Za-z.+-]{1,32}$")
    clock: AwareDatetime


class EventIn(BaseModel):
    id: str = Field(pattern=r"^[A-Za-z0-9_-]{1,64}$")
    type: str = Field(min_length=1, max_length=64)
    time: AwareDatetime
    message: str = Field(default="", max_length=200)


class EventsIn(BaseModel):
    events: list[EventIn] = Field(max_length=MAX_EVENTS)


class AckIn(BaseModel):
    result: Literal["shown", "not_shown"]


def refuse(e: AgentError) -> HTTPException:
    return HTTPException(e.status, e.detail)


def agent_hub(request: Request) -> AgentHub:
    hub: AgentHub = request.app.state.hub
    return hub


Hub = Annotated[AgentHub, Depends(agent_hub)]


def paired_agent(request: Request, hub: Hub) -> Row:
    """The PC this request comes from, by its Bearer token. Cookies are never looked at."""
    scheme, _, token = request.headers.get("authorization", "").partition(" ")
    agent = hub.authenticate(token.strip()) if scheme.lower() == "bearer" else None
    if agent is None:
        raise HTTPException(401, "This PC isn't paired with this hub", headers={"WWW-Authenticate": "Bearer"})
    return agent


Agent = Annotated[Row, Depends(paired_agent)]
router = APIRouter(prefix=PREFIX)


@router.post("/pair")
def pair(body: PairIn, request: Request, hub: Hub) -> dict[str, Any]:
    address = request.client.host if request.client else "?"
    try:
        agent_id, token = hub.pair(body.code.strip(), address)
    except AgentError as e:
        raise refuse(e) from None
    return {"agent_id": agent_id, "token": token}


@router.post("/checkin")
def checkin(body: CheckinIn, agent: Agent, hub: Hub) -> dict[str, Any]:
    return hub.checkin(agent, body.version, body.clock)


@router.post("/events")
def events(body: EventsIn, agent: Agent, hub: Hub) -> dict[str, Any]:
    reported = [Reported(e.id, e.type, e.time, e.message) for e in body.events]
    return {"results": hub.report(agent, reported)}


@router.post("/commands/{command_id}/ack")
def ack(command_id: int, body: AckIn, agent: Agent, hub: Hub) -> dict[str, bool]:
    if not hub.ack(agent, command_id, body.result):
        raise HTTPException(404, "No such command")
    return {"ok": True}


def create_agent_app(hub: AgentHub) -> FastAPI:
    app = FastAPI(title="PC Monitor agent API", docs_url=None, redoc_url=None, openapi_url=None)
    app.state.hub = hub
    app.add_exception_handler(RequestValidationError, invalid)
    app.add_middleware(BodyLimit, limit=MAX_BODY)
    app.include_router(router)
    return app
