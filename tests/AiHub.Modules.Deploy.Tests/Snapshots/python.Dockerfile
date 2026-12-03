FROM python:3.13-slim-bookworm AS dependencies
COPY . /src/
WORKDIR /src/frontend
RUN python -m venv /venv && if [ -f requirements.txt ]; then /venv/bin/pip install -r requirements.txt; elif [ -f Pipfile ]; then pip install pipenv && (export PIPENV_ACTIVE=1 VIRTUAL_ENV=/venv PATH="/venv/bin:$PATH"; if [ -f Pipfile.lock ]; then pipenv sync; else pipenv install; fi); else /venv/bin/pip install .; fi && /venv/bin/pip install 'uvicorn<1' 'gunicorn<24' 
FROM dependencies AS build
RUN mkdir /out && cp -a . /out/ && if file=$(find . -mindepth 2 -maxdepth 3 -name wsgi.py | head -n 1) && [ -n "$file" ]; then server=gunicorn; object=application; elif file=$(find . -mindepth 2 -maxdepth 3 -name asgi.py | head -n 1) && [ -n "$file" ]; then server=uvicorn; object=application; else if [ -f main.py ]; then file=./main.py; else file=./app.py; fi; if grep -q Flask "$file"; then server=gunicorn; else server=uvicorn; fi; object=app; fi; module=${file#./}; module=${module%.py}; module=$(printf '%s' "$module" | tr / .); if [ "$server" = gunicorn ]; then args='--bind 0.0.0.0:$PORT'; else args='--host 0.0.0.0 --port $PORT'; fi; printf 'exec /venv/bin/%s %s %s:%s\n' "$server" "$args" "$module" "$object" > /out/.aihub-start
FROM python:3.13-slim-bookworm
WORKDIR /app
COPY --from=build /venv/ /venv/
COPY --from=build /out/ ./
USER 65532
ENTRYPOINT ["sh", ".aihub-start"]
